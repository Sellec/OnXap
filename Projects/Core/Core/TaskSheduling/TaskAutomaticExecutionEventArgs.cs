using System.ComponentModel;

namespace OnXap.TaskSheduling
{
    /// <summary>
    /// Параметры события перед автоматическим запуском задачи.
    /// </summary>
    public sealed class TaskAutomaticExecutionEventArgs : CancelEventArgs
    {
        internal TaskAutomaticExecutionEventArgs(TaskDescription taskDescription)
        {
            Task = taskDescription;
        }

        /// <summary>
        /// Задача, которую планировщик собирается запустить автоматически.
        /// </summary>
        public TaskDescription Task { get; }
    }
}
