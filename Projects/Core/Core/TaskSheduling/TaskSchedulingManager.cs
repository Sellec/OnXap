using Microsoft.EntityFrameworkCore;
using NCrontab;
using OnUtils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OnXap.TaskSheduling
{
    /// <summary>
    /// Позволяет управлять задачами.
    /// </summary>
    public class TaskSchedulingManager : Core.CoreComponentBase, Core.IComponentSingleton, OnUtils.Architecture.AppCore.Listeners.IAppCoreStopListener
    {
        private static readonly string _executionInstanceInfo = GetExecutionInstanceInfo();

        /// <summary>
        /// Идентификаторы экземпляра приложения и текущего управляемого потока для диагностики выполнения задач.
        /// </summary>
        public static string ExecutionContextInfo => $"{_executionInstanceInfo}; ThreadID={Thread.CurrentThread.ManagedThreadId}";

        private static string GetExecutionInstanceInfo()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                return $"Host={Environment.MachineName}; PID={process.Id}; AppDomain={AppDomain.CurrentDomain.Id}; Instance={Guid.NewGuid():N}";
        }
        private ConcurrentDictionary<string, TaskDescription> _taskList = new ConcurrentDictionary<string, TaskDescription>();
        private readonly object _executionSyncRoot = new object();
        private readonly Dictionary<string, int> _executions = new Dictionary<string, int>();
        private int _activeExecutions;
        private volatile bool _shutdownStarted;
        private CancellationTokenSource _schedulerCancellation;
        private Thread _dispatcherThread;

        /// <summary>
        /// Вызывается непосредственно перед выполнением тела задачи.
        /// Возвращаемое значение не интерпретируется планировщиком и передается в <see cref="AfterExecute"/>.
        /// </summary>
        public Func<TaskDescription, object> BeforeExecute { get; set; }

        /// <summary>
        /// Вызывается после выполнения тела задачи.
        /// Получает состояние, возвращенное <see cref="BeforeExecute"/>, результат выполнения и исключение задачи.
        /// Не вызывается для задач, которые фактически не запускались (например, <see cref="TaskExecuted.Disabled"/> и <see cref="TaskExecuted.ParallelPrevented"/>).
        /// </summary>
        public Action<TaskDescription, object, TaskExecuted, Exception> AfterExecute { get; set; }

        /// <summary>
        /// Вызывается перед автоматическим запуском задачи, в том числе при запуске вне расписания.
        /// Позволяет отменить запуск задачи в текущем экземпляре приложения без изменения настроек задачи.
        /// Не вызывается при явном запуске через <see cref="ExecuteTask(TaskDescription)"/>.
        /// Подписку можно установить до запуска ядра приложения.
        /// </summary>
        public static event EventHandler<TaskAutomaticExecutionEventArgs> BeforeAutomaticExecute;

        private object _jobsSyncRoot = new object();
        private List<JobInternal> _jobsList = new List<JobInternal>();
        private Dictionary<string, Action> _delayedTaskRegistration = new Dictionary<string, Action>();

        #region Управление задачами.
        /// <summary>
        /// Позволяет зарегистрировать задачу. Если задача ранее была зарегистрирована, то обновляет параметры ранее зарегистрированной задачи.
        /// </summary>
        /// <returns>Возвращает зарегистрированную задачу.</returns>
        /// <exception cref="ArgumentNullException">Возникает, если <paramref name="taskRequest"/> равен null.</exception>
        /// <exception cref="ArgumentException">Возникает, если не указано имя задачи.</exception>
        /// <exception cref="ArgumentException">Возникает, если не указан уникальный ключ задачи.</exception>
        public TaskDescription RegisterTask(TaskRequest taskRequest)
        {
            if (taskRequest == null) throw new ArgumentNullException(nameof(taskRequest));
            if (string.IsNullOrEmpty(taskRequest.Name)) throw new ArgumentException("Имя задачи не может быть пустым.", nameof(taskRequest.Name));
            if (string.IsNullOrEmpty(taskRequest.UniqueKey)) throw new ArgumentException("Уникальный ключ задачи не может быть пустым.", nameof(taskRequest.UniqueKey));
            if (taskRequest.Schedules?.GroupBy(x=>x.GetUniqueKey()).Any(x=>x.Count() > 1) ?? false) throw new ArgumentException("В задаче есть повторяющиеся правила запуска.", nameof(taskRequest.Schedules));

            try
            {
                var taskDescription = _taskList.AddOrUpdate(taskRequest.UniqueKey,
                    key => UpdateTask(new TaskDescription(), taskRequest),
                    (key, old) => UpdateTask(old, taskRequest)
                );
                PrepareTaskSchedules(taskDescription);
                return taskDescription;
            }
            catch (Exception ex)
            {
                this.RegisterEvent(Journaling.EventType.CriticalError, "Ошибка во время регистрации задачи", null, ex);
                throw new Exception("Неожиданная ошибка во время регистрации задачи.");
            }
        }

        private TaskDescription UpdateTask(TaskDescription taskDescription, TaskRequest taskRequest)
        {
            using (var db = new Db.DataContext())
            {
                var taskDb = db.Task.Where(x => x.UniqueKey == taskRequest.UniqueKey).Include(x => x.TaskSchedules).FirstOrDefault();
                if (taskDb == null)
                {
                    taskDb = new Db.Task()
                    {
                        Name = taskRequest.Name,
                        Description = taskRequest.Description,
                        IsEnabled = null,
                        TaskSchedules = new List<Db.TaskSchedule>(),
                        UniqueKey = taskRequest.UniqueKey
                    };
                    db.Task.Add(taskDb);
                    db.SaveChanges();
                }

                taskDb.Name = taskRequest.Name;
                taskDb.Description = taskRequest.Description;

                if (!taskRequest.TaskOptions.HasFlag(TaskOptions.AllowDisabling))
                {
                    taskDb.IsEnabled = null;
                }

                if (!taskRequest.TaskOptions.HasFlag(TaskOptions.AllowManualSchedule) && taskDb.TaskSchedules.Count > 0)
                {
                    db.TaskSchedule.RemoveRange(taskDb.TaskSchedules);
                    taskDb.TaskSchedules.Clear();
                }
                db.SaveChanges();

                var schedules = new List<TaskSchedule>();
                foreach (var scheduleDb in taskDb.TaskSchedules)
                {
                    TaskSchedule taskSchedule = null;
                    if (scheduleDb.DateTimeFixed.HasValue)
                    {
                        taskSchedule = new TaskFixedTimeSchedule(new DateTimeOffset(scheduleDb.DateTimeFixed.Value.Ticks, TimeSpan.Zero));
                    }
                    else if (!string.IsNullOrEmpty(scheduleDb.Cron))
                    {
                        taskSchedule = new TaskCronSchedule(scheduleDb.Cron);
                    }

                    if (taskSchedule == null)
                    {
                        continue;
                    }
                    taskSchedule.IsEnabled = scheduleDb.IsEnabled;
                    schedules.Add(taskSchedule);
                }

                taskDescription.Id = taskDb.Id;
                taskDescription.Name = taskRequest.Name;
                taskDescription.Description = taskRequest.Description;
                taskDescription.ExecutionLambda = taskRequest.ExecutionLambda;
                taskDescription.CancellationToken = _schedulerCancellation.Token;
                taskDescription.IsConfirmed = true;
                taskDescription.UniqueKey = taskRequest.UniqueKey;
                taskDescription.IsEnabled = taskDb.IsEnabled ?? taskRequest.IsEnabled;
                taskDescription.TaskOptions = taskRequest.TaskOptions;
                taskDescription.Schedules = new ReadOnlyCollection<TaskSchedule>(taskRequest.Schedules ?? new List<TaskSchedule>());
                taskDescription.ManualSchedules = new ReadOnlyCollection<TaskSchedule>(schedules.GroupBy(x => x.GetUniqueKey()).Select(x=>x.First()).ToList());
                taskDescription.JournalOptions = taskRequest.JournalOptions;
            }
            return taskDescription;
        }

        /// <summary>
        /// Возвращает список задач.
        /// </summary>
        /// <param name="onlyConfirmed">Если равно true, то возвращает только подтвержденные задачи (см. <see cref="TaskDescription.IsConfirmed"/>.</param>
        public List<TaskDescription> GetTaskList(bool onlyConfirmed)
        {
            try
            {
                var list = _taskList.Values.ToDictionary(x => x.Id, x => x);
                if (!onlyConfirmed)
                {
                    using (var db = new Db.DataContext())
                    {
                        var query = db.Task.Include(x => x.TaskSchedules);
                        var taskList = query.ToList();
                        foreach (var taskDb in taskList)
                        {
                            if (list.ContainsKey(taskDb.Id)) continue;

                            var schedules = new List<TaskSchedule>();
                            foreach (var scheduleDb in taskDb.TaskSchedules)
                            {
                                TaskSchedule taskSchedule = null;
                                if (scheduleDb.DateTimeFixed.HasValue)
                                {
                                    taskSchedule = new TaskFixedTimeSchedule(new DateTimeOffset(scheduleDb.DateTimeFixed.Value.Ticks, TimeSpan.Zero));
                                }
                                else if (!string.IsNullOrEmpty(scheduleDb.Cron))
                                {
                                    taskSchedule = new TaskCronSchedule(scheduleDb.Cron);
                                }

                                if (taskSchedule == null)
                                {
                                    continue;
                                }
                                taskSchedule.IsEnabled = scheduleDb.IsEnabled;
                                schedules.Add(taskSchedule);
                            }

                            var taskDescription = new TaskDescription
                            {
                                Id = taskDb.Id,
                                Name = taskDb.Name,
                                Description = taskDb.Description,
                                ExecutionLambda = null,
                                IsConfirmed = false,
                                UniqueKey = taskDb.UniqueKey,
                                IsEnabled = taskDb.IsEnabled ?? false,
                                TaskOptions = TaskOptions.None,
                                Schedules = new ReadOnlyCollection<TaskSchedule>(new List<TaskSchedule>()),
                                ManualSchedules = new ReadOnlyCollection<TaskSchedule>(schedules)
                            };
                            list[taskDb.Id] = taskDescription;
                        }
                    }
                }
                return list.Values.ToList();
            }
            catch (Exception ex)
            {
                this.RegisterEvent(Journaling.EventType.CriticalError, "Ошибка во время получения списка задач", null, ex);
                throw new Exception("Неожиданная ошибка во время получения списка задач.");
            }
        }

        private void PrepareTaskSchedules(TaskDescription taskDescription)
        {
            foreach (var schedule in taskDescription.ManualSchedules)
            {
                var scheduleUniqueKey = schedule.GetUniqueKey();
                var uniqueKey = $"task_{taskDescription.UniqueKey}_sc_{scheduleUniqueKey}";

                if (!schedule.IsEnabled)
                {
                    lock (_jobsSyncRoot)
                    {
                        _jobsList.RemoveAll(x => x.JobName == uniqueKey);
                        _delayedTaskRegistration?.Remove(uniqueKey);
                    }
                    continue;
                }

                if (schedule is TaskCronSchedule taskCronSchedule)
                {
                    SetTask(uniqueKey, taskCronSchedule.CronExpression, () => ExecuteTask(taskDescription.UniqueKey, scheduleUniqueKey));
                }
                else if (schedule is TaskFixedTimeSchedule taskFixedTimeSchedule)
                {
                    SetTask(uniqueKey, taskFixedTimeSchedule.DateTime, () => ExecuteTask(taskDescription.UniqueKey, scheduleUniqueKey));
                }
            }
            foreach (var schedule in taskDescription.Schedules)
            {
                var scheduleUniqueKey = schedule.GetUniqueKey();
                var uniqueKey = $"task_{taskDescription.UniqueKey}_sc_{scheduleUniqueKey}";

                if (schedule is TaskCronSchedule taskCronSchedule)
                {
                    SetTask(uniqueKey, taskCronSchedule.CronExpression, () => ExecuteTask(taskDescription.UniqueKey, scheduleUniqueKey));
                }
                else if (schedule is TaskFixedTimeSchedule taskFixedTimeSchedule)
                {
                    SetTask(uniqueKey, taskFixedTimeSchedule.DateTime, () => ExecuteTask(taskDescription.UniqueKey, scheduleUniqueKey));
                }
            }
        }

        /// <summary>
        /// Позволяет изменить состояние задачи.
        /// </summary>
        /// <param name="taskDescription">Зарегистрированная задача.</param>
        /// <param name="isEnabled">Новое состояние задачи.</param>
        /// <exception cref="ArgumentNullException">Возникает, если <paramref name="taskDescription"/> равен null.</exception>
        /// <exception cref="InvalidOperationException">Возникает, если задача не зарегистрирована.</exception>
        /// <exception cref="InvalidOperationException">Возникает, если для задачи запрещено изменение состояния (см. <see cref="TaskOptions.AllowDisabling"/>).</exception>
        public void SetTaskEnabled(TaskDescription taskDescription, bool isEnabled)
        {
            if (taskDescription == null) throw new ArgumentNullException(nameof(taskDescription));
            if (!_taskList.TryGetValue(taskDescription.UniqueKey, out var taskDescription2)) throw new InvalidOperationException("Неизвестная задача.");
            if (!taskDescription2.TaskOptions.HasFlag(TaskOptions.AllowDisabling)) throw new InvalidOperationException("Для задачи запрещено изменение состояния.");
            taskDescription2.IsEnabled = isEnabled;
            taskDescription.IsEnabled = isEnabled;
        }

        /// <summary>
        /// Позволяет изменить список дополнительных правил задачи.
        /// </summary>
        /// <param name="taskDescription">Зарегистрированная задача.</param>
        /// <param name="scheduleList">Список правил задачи.</param>
        /// <exception cref="ArgumentNullException">Возникает, если <paramref name="taskDescription"/> равен null.</exception>
        /// <exception cref="InvalidOperationException">Возникает, если задача не зарегистрирована.</exception>
        /// <exception cref="InvalidOperationException">Возникает, если для задачи запрещено изменение списка правил (см. <see cref="TaskOptions.AllowManualSchedule"/>).</exception>
        public void SetTaskManualScheduleList(TaskDescription taskDescription, List<TaskSchedule> scheduleList)
        {
            if (taskDescription == null) throw new ArgumentNullException(nameof(taskDescription));
            if (!_taskList.TryGetValue(taskDescription.UniqueKey, out var taskDescription2)) throw new InvalidOperationException("Неизвестная задача.");
            if (!taskDescription2.TaskOptions.HasFlag(TaskOptions.AllowManualSchedule)) throw new InvalidOperationException("Для задачи запрещено изменение списка правил.");
            if (scheduleList?.GroupBy(x => x.GetUniqueKey()).Any(x => x.Count() > 1) ?? false) throw new ArgumentException("В списке есть повторяющиеся правила запуска.", nameof(scheduleList));

            try
            {
                var schedules = scheduleList?.ToDictionary(x => x.GetUniqueKey(), x => x);
                var collection = new ReadOnlyCollection<TaskSchedule>(scheduleList ?? new List<TaskSchedule>());

                using (var db = new Db.DataContext())
                {
                    var list = db.TaskSchedule.Where(x => x.IdTask == taskDescription2.Id).ToList();

                    var listToRemove = list.Where(x => !schedules.ContainsKey(x.GetUniqueKey())).ToList();
                    db.TaskSchedule.RemoveRange(listToRemove);

                    var isChanged = listToRemove.Count > 0;

                    list.Where(x => schedules.ContainsKey(x.GetUniqueKey())).ForEach(x =>
                    {
                        isChanged = isChanged || x.IsEnabled != schedules[x.GetUniqueKey()].IsEnabled;
                        x.IsEnabled = schedules[x.GetUniqueKey()].IsEnabled;
                    });

                    schedules.ForEach(pair =>
                    {
                        if (!list.Any(x => x.GetUniqueKey() == pair.Key))
                        {
                            if (pair.Value is TaskCronSchedule taskCronSchedule)
                            {
                                isChanged = true;
                                db.TaskSchedule.Add(new Db.TaskSchedule()
                                {
                                    IdTask = taskDescription2.Id,
                                    IsEnabled = pair.Value.IsEnabled,
                                    Cron = taskCronSchedule.CronExpression
                                });
                            }
                            else if (pair.Value is TaskFixedTimeSchedule taskFixedTimeSchedule)
                            {
                                isChanged = true;
                                db.TaskSchedule.Add(new Db.TaskSchedule()
                                {
                                    IdTask = taskDescription2.Id,
                                    IsEnabled = pair.Value.IsEnabled,
                                    DateTimeFixed = taskFixedTimeSchedule.DateTime.UtcDateTime
                                });
                            }
                        }
                    });

                    if (isChanged) db.SaveChanges();

                    taskDescription2.ManualSchedules = collection;
                    taskDescription.ManualSchedules = collection;
                    PrepareTaskSchedules(taskDescription2);
                }
            }
            catch (Exception ex)
            {
                this.RegisterEvent(Journaling.EventType.CriticalError, "Ошибка во время сохранения списка правил", null, ex);
                throw new Exception("Неожиданная ошибка во время сохранения списка правил.");
            }
        }
        #endregion

        #region Запуск задач
        /// <summary>
        /// </summary>
        protected sealed override void OnStarting()
        {
            _schedulerCancellation = CancellationTokenSource.CreateLinkedTokenSource(AppCore.StoppingToken, CancellationToken.None);
            this.RegisterJournal("Журнал планировщика задач");
        }

        /// <summary>
        /// </summary>
        protected sealed override void OnStarted()
        {
            _dispatcherThread = new Thread(DispatchTasks)
            {
                IsBackground = true,
                Name = "OnXap.TaskScheduler",
                Priority = ThreadPriority.Normal
            };
            _dispatcherThread.Start();
        }

        private void DispatchTasks()
        {
            var cancellationToken = _schedulerCancellation.Token;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(DispatchTasks)}: Планировщик запущен. [{ExecutionContextInfo}; DomainName={AppDomain.CurrentDomain.FriendlyName}]");
                while (!cancellationToken.IsCancellationRequested)
                {
                    var timeStart = stopwatch.Elapsed;
                    try
                    {
                        CheckTasks();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(CheckTasks)}: {ex}. [{ExecutionContextInfo}]");
                    }

                    // Учитываем время диспетчеризации; пропущенные тики не накапливаются.
                    var waitTime = TimeSpan.FromSeconds(5) - (stopwatch.Elapsed - timeStart);
                    if (waitTime > TimeSpan.Zero && cancellationToken.WaitHandle.WaitOne(waitTime)) break;
                }
            }
            finally
            {
                Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(DispatchTasks)}: Диспетчеризация задач остановлена. [{ExecutionContextInfo}; DomainName={AppDomain.CurrentDomain.FriendlyName}]");
            }
        }

        void OnUtils.Architecture.AppCore.Listeners.IAppCoreStopListener.OnAppCoreStopping()
        {
            StopScheduler();
        }

        private void StopScheduler()
        {
            lock (_executionSyncRoot)
            {
                if (_shutdownStarted) return;
                _shutdownStarted = true;
            }

            var timeout = TimeSpan.FromSeconds(30);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _schedulerCancellation?.Cancel();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(StopScheduler)}: ошибка отмены: {ex}. [{ExecutionContextInfo}]");
            }

            var dispatcherThread = _dispatcherThread;
            if (dispatcherThread != null && dispatcherThread != Thread.CurrentThread)
            {
                var remaining = timeout - stopwatch.Elapsed;
                if (!dispatcherThread.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                    Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(StopScheduler)}: истекло время ожидания диспетчера. [{ExecutionContextInfo}]");
            }

            int activeExecutions;
            lock (_executionSyncRoot)
            {
                while (_activeExecutions > 0)
                {
                    var remaining = timeout - stopwatch.Elapsed;
                    if (remaining <= TimeSpan.Zero || !Monitor.Wait(_executionSyncRoot, remaining)) break;
                }
                activeExecutions = _activeExecutions;
            }
            if (activeExecutions > 0)
                Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(StopScheduler)}: истекло время ожидания задач, продолжают выполняться {activeExecutions}. [{ExecutionContextInfo}]");
        }

        /// <summary>
        /// </summary>
        protected sealed override void OnStop()
        {
            StopScheduler();

            if (Monitor.TryEnter(_jobsSyncRoot))
            {
                try { _jobsList.Clear(); _delayedTaskRegistration?.Clear(); }
                finally { Monitor.Exit(_jobsSyncRoot); }
            }
        }

        private bool CanStartTasks()
        {
            return !_shutdownStarted && !_schedulerCancellation.IsCancellationRequested && AppCore.GetState() == OnUtils.Architecture.AppCore.CoreComponentState.Started;
        }

        private void CheckTasks()
        {
            List<JobInternal> jobsListSnapshot;
            lock (_jobsSyncRoot)
            {
                if (!CanStartTasks()) return;

                var list = _delayedTaskRegistration;
                _delayedTaskRegistration = null;
                list?.Values.ForEach(x => x());

                var offset = AppCore.Get<Modules.CoreModule.CoreModule>().ApplicationTimeZoneInfo.BaseUtcOffset;
                var appTime = DateTime.UtcNow.Add(offset);

                jobsListSnapshot = _jobsList.Where(job => job.ClosestOccurrence <= appTime).ToList();
                _jobsList.RemoveAll(job => job.CronSchedule == null && job.ClosestOccurrence <= appTime);
                jobsListSnapshot.Where(job => job.CronSchedule != null).ForEach(job => job.ClosestOccurrence = job.CronSchedule.GetNextOccurrence(appTime));
            }

            foreach (var job in jobsListSnapshot)
            {
                if (!CanStartTasks()) break;
                try
                {
                    job.ExecutionDelegate();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"{typeof(TaskSchedulingManager).FullName}.{nameof(CheckTasks)}: ошибка диспетчеризации '{job.JobName}': {ex}. [{ExecutionContextInfo}]");
                }
            }
        }

        void SetTask(string name, string cronExpression, Action taskDelegate)
        {
            lock (_jobsSyncRoot)
            {
                if (_jobsList.Any(x => x.JobName == name))
                    _jobsList.RemoveAll(x => x.JobName == name);

                var schedule = CrontabSchedule.Parse(cronExpression);
                var baseTime = DateTime.UtcNow;

                if (_delayedTaskRegistration != null)
                {
                    _delayedTaskRegistration[name] = () => _jobsList.Add(new JobInternal()
                    {
                        CronSchedule = schedule,
                        JobName = name,
                        ExecutionDelegate = taskDelegate,
                        ClosestOccurrence = schedule.GetNextOccurrence(baseTime.Add(AppCore.Get<Modules.CoreModule.CoreModule>().ApplicationTimeZoneInfo.BaseUtcOffset))
                    });
                }
                else
                {
                    _jobsList.Add(new JobInternal()
                    {
                        CronSchedule = schedule,
                        JobName = name,
                        ExecutionDelegate = taskDelegate,
                        ClosestOccurrence = schedule.GetNextOccurrence(baseTime.Add(AppCore.Get<Modules.CoreModule.CoreModule>().ApplicationTimeZoneInfo.BaseUtcOffset))
                    });
                }
            }
        }

        void SetTask(string name, DateTimeOffset startTime, Action taskDelegate)
        {
            lock (_jobsSyncRoot)
            {
                if (_jobsList.Any(x => x.JobName == name))
                    _jobsList.RemoveAll(x => x.JobName == name);

                _delayedTaskRegistration?.Remove(name);
                if (startTime < DateTimeOffset.Now) return;

                if (_delayedTaskRegistration != null)
                {
                    _delayedTaskRegistration[name] = () => _jobsList.Add(new JobInternal()
                    {
                        CronSchedule = null,
                        JobName = name,
                        ExecutionDelegate = taskDelegate,
                        ClosestOccurrence = startTime.UtcDateTime.Add(AppCore.Get<Modules.CoreModule.CoreModule>().ApplicationTimeZoneInfo.BaseUtcOffset)
                    });
                }
                else
                {
                    _jobsList.Add(new JobInternal()
                    {
                        CronSchedule = null,
                        JobName = name,
                        ExecutionDelegate = taskDelegate,
                        ClosestOccurrence = startTime.UtcDateTime.Add(AppCore.Get<Modules.CoreModule.CoreModule>().ApplicationTimeZoneInfo.BaseUtcOffset)
                    });
                }
            }
        }

        private void ExecuteTask(string taskUniqueKey, string scheduleUniqueKey)
        {
            if (!CanStartTasks()) return;

            if (!_taskList.TryGetValue(taskUniqueKey, out var taskDescription))
            {
                this.RegisterEvent(Journaling.EventType.Error, "Ошибка запуска", $"Задача не найдена. Ключ задачи - '{taskUniqueKey}'. [{ExecutionContextInfo}]");
                return;
            }

            if (!IsScheduleEnabled(taskDescription, scheduleUniqueKey)) return;

            QueueTask(taskDescription, true, scheduleUniqueKey);
        }

        private bool IsScheduleEnabled(TaskDescription taskDescription, string scheduleUniqueKey)
        {
            var schedule = taskDescription.Schedules.Where(x => x.GetUniqueKey() == scheduleUniqueKey).FirstOrDefault();
            if (schedule == null)
                schedule = taskDescription.ManualSchedules.Where(x => x.GetUniqueKey() == scheduleUniqueKey).FirstOrDefault();
            return schedule != null && schedule.IsEnabled;
        }

        private Task<TaskExecuted> QueueTask(TaskDescription taskDescription, bool isAutomatic, string scheduleUniqueKey = null)
        {
            lock (_executionSyncRoot)
            {
                if (!CanStartTasks()) return Task.FromResult(_schedulerCancellation.IsCancellationRequested || _shutdownStarted ? TaskExecuted.Canceled : TaskExecuted.Disabled);
                if (!taskDescription.IsEnabled) return Task.FromResult(TaskExecuted.Disabled);

                _executions.TryGetValue(taskDescription.UniqueKey, out var executionCount);
                if (executionCount > 0 && taskDescription.TaskOptions.HasFlag(TaskOptions.PreventParallelExecution))
                    return Task.FromResult(TaskExecuted.ParallelPrevented);

                _executions[taskDescription.UniqueKey] = executionCount + 1;
            }

            bool queued = false;
            try
            {
                if (isAutomatic && !CanExecuteAutomatically(taskDescription)) return Task.FromResult(TaskExecuted.Disabled);
                if (!CanStartTasks()) return Task.FromResult(TaskExecuted.Canceled);

                var queueTime = System.Diagnostics.Stopwatch.GetTimestamp();
                // Отмена проверяется внутри делегата, чтобы finally освободил блокировку даже при остановке ядра.
                var task = Task.Factory.StartNew(() => ExecuteQueuedTask(taskDescription, isAutomatic, queueTime, scheduleUniqueKey), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
                queued = true;
                return task;
            }
            finally
            {
                if (!queued) ReleaseExecution(taskDescription.UniqueKey, false);
            }
        }

        private TaskExecuted ExecuteQueuedTask(TaskDescription taskDescription, bool isAutomatic, long queueTime, string scheduleUniqueKey)
        {
            bool active = false;
            try
            {
                lock (_executionSyncRoot)
                {
                    if (!CanStartTasks()) return TaskExecuted.Canceled;
                    if (!taskDescription.IsEnabled) return TaskExecuted.Disabled;
                    if (scheduleUniqueKey != null && !IsScheduleEnabled(taskDescription, scheduleUniqueKey)) return TaskExecuted.Disabled;
                    _activeExecutions++;
                    active = true;
                }
                return ExecuteTaskInternal(taskDescription, isAutomatic, queueTime);
            }
            finally
            {
                ReleaseExecution(taskDescription.UniqueKey, active);
            }
        }

        private void ReleaseExecution(string taskUniqueKey, bool active)
        {
            lock (_executionSyncRoot)
            {
                if (_executions[taskUniqueKey] == 1)
                    _executions.Remove(taskUniqueKey);
                else
                    _executions[taskUniqueKey]--;

                if (active)
                {
                    _activeExecutions--;
                    if (_activeExecutions == 0) Monitor.PulseAll(_executionSyncRoot);
                }
            }
        }

        private TaskExecuted ExecuteTaskInternal(TaskDescription taskDescription, bool isAutomatic, long queueTime)
        {
            var cancellationToken = taskDescription.CancellationToken;
            var queueDelay = (System.Diagnostics.Stopwatch.GetTimestamp() - queueTime) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var executionContextInfo = $"{ExecutionContextInfo}; Source={(isAutomatic ? "Auto" : "Manual")}; QueueDelayMs={Math.Round(queueDelay, 3)}";
            object executionState = null;
            bool executionStarted = false;

            try
            {
                if (cancellationToken.IsCancellationRequested) return TaskExecuted.Canceled;

                var idItemType = Core.Items.ItemTypeFactory.GetItemType<Db.Task>().IdItemType;
                var itemKey = new Core.Items.ItemKey(idItemType, taskDescription.Id);
                if (cancellationToken.IsCancellationRequested) return TaskExecuted.Canceled;
                if (!taskDescription.IsEnabled) return TaskExecuted.Disabled;

                if (!(taskDescription.JournalOptions != null && taskDescription.JournalOptions.LimitByLastNDays.HasValue && taskDescription.JournalOptions.LimitByLastNDays <= 0))
                    this.RegisterEventForItem(itemKey, Journaling.EventType.Info, "Запуск", $"Запуск задачи '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}'). [{executionContextInfo}]");

                executionState = InvokeBeforeExecute(taskDescription);
                executionStarted = true;
                var timeStart = DateTime.Now;

                cancellationToken.ThrowIfCancellationRequested();
                taskDescription.ExecutionLambda.Compile().Invoke(taskDescription);

                InvokeAfterExecute(taskDescription, executionState, TaskExecuted.Executed, null);
                executionStarted = false;

                if (!(taskDescription.JournalOptions != null && taskDescription.JournalOptions.LimitByLastNDays.HasValue && taskDescription.JournalOptions.LimitByLastNDays <= 0))
                    this.RegisterEventForItem(itemKey, Journaling.EventType.Info, "Завершение", $"Задача '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}') выполнена за {Math.Round((DateTime.Now - timeStart).TotalSeconds, 3)} сек. [{executionContextInfo}]");

                return TaskExecuted.Executed;
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken == cancellationToken)
            {
                if (executionStarted)
                    InvokeAfterExecute(taskDescription, executionState, TaskExecuted.Canceled, null);

                if (!(taskDescription.JournalOptions != null && taskDescription.JournalOptions.LimitByLastNDays.HasValue && taskDescription.JournalOptions.LimitByLastNDays <= 0))
                    this.RegisterEvent(Journaling.EventType.Info, "Отмена", $"Задача '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}') отменена. [{executionContextInfo}]");
                return TaskExecuted.Canceled;
            }
            catch (Exception ex)
            {
                if (executionStarted)
                    InvokeAfterExecute(taskDescription, executionState, TaskExecuted.Faulted, ex);

                if (!(taskDescription.JournalOptions != null && taskDescription.JournalOptions.LimitByLastNDays.HasValue && taskDescription.JournalOptions.LimitByLastNDays <= 0))
                    this.RegisterEvent(Journaling.EventType.Info, "Ошибка выполнения", $"Неожиданная ошибка выполнения задачи '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}'). [{executionContextInfo}]", ex);
                return TaskExecuted.Faulted;
            }
        }

        private bool CanExecuteAutomatically(TaskDescription taskDescription)
        {
            try
            {
                var handler = BeforeAutomaticExecute;
                if (handler == null) return true;

                var args = new TaskAutomaticExecutionEventArgs(taskDescription);
                handler(this, args);
                return !args.Cancel;
            }
            catch (Exception ex)
            {
                try
                {
                    this.RegisterEvent(
                        Journaling.EventType.Error,
                        "Ошибка BeforeAutomaticExecute задачи",
                        $"Задача '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}'). [{ExecutionContextInfo}]",
                        ex);
                }
                catch
                {
                }
                return false;
            }
        }

        private object InvokeBeforeExecute(TaskDescription taskDescription)
        {
            try
            {
                return BeforeExecute?.Invoke(taskDescription);
            }
            catch (Exception ex)
            {
                try
                {
                    this.RegisterEvent(
                        Journaling.EventType.Error,
                        "Ошибка BeforeExecute задачи",
                        $"Задача '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}'). [{ExecutionContextInfo}]",
                        ex);
                }
                catch
                {
                }
                return null;
            }
        }

        private void InvokeAfterExecute(TaskDescription taskDescription, object state, TaskExecuted result, Exception exception)
        {
            try
            {
                AfterExecute?.Invoke(taskDescription, state, result, exception);
            }
            catch (Exception ex)
            {
                try
                {
                    this.RegisterEvent(
                        Journaling.EventType.Error,
                        "Ошибка AfterExecute задачи",
                        $"Задача '{taskDescription.Name}' (№{taskDescription.Id} / '{taskDescription.UniqueKey}'). [{ExecutionContextInfo}]",
                        ex);
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Позволяет инициировать немедленный запуск задачи в отдельном объекте <see cref="Task"/>.
        /// </summary>
        /// <param name="taskDescription">Запускаемая задача.</param>
        /// <return>Возвращает объект <see cref="Task"/>.</return>
        public Task<TaskExecuted> ExecuteTask(TaskDescription taskDescription)
        {
            if (!_taskList.Any(x => x.Value == taskDescription)) throw new InvalidOperationException("Задача не зарегистрирована.");
            return QueueTask(taskDescription, false);
        }

        /// <summary>
        /// Инициирует автоматический запуск задачи вне расписания с учетом <see cref="BeforeAutomaticExecute"/>.
        /// </summary>
        internal Task<TaskExecuted> ExecuteTaskAutomatically(TaskDescription taskDescription)
        {
            if (!_taskList.Any(x => x.Value == taskDescription)) throw new InvalidOperationException("Задача не зарегистрирована.");
            return QueueTask(taskDescription, true);
        }
        #endregion
    }
}
