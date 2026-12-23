using NLog;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

namespace Shared.Data
{
    public abstract class Property : IProperty
    {
        protected static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private readonly IProperty parentProperty;
        public IProperty ParentProperty
        {
            get { return parentProperty; }
        }

        private readonly List<IProperty> childProperties;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>
        /// Invokes the PropertyChanged event without any additional logic.
        /// Use this when you need to fire the event but skip intermediate class overrides.
        /// </summary>
        protected void InvokePropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected virtual void NotifyPropertyChanged(string propertyName = "")
        {
            // A failing handler is logged, not rethrown. This used to be "async void", so a handler
            // exception went to the thread pool: the .NET Framework helper survived it only through
            // legacyUnhandledExceptionPolicy, and .NET 10 (1.9.9) would terminate the process.
            try
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
            catch (System.Exception ex)
            {
                Logger.Error(ex, $"PropertyChanged handler failed for {GetType().Name}");
            }
        }

        public List<IProperty> ChildProperties
        {
            get { return childProperties; }
        }

        protected Property()
        {
            parentProperty = null;
            childProperties = new List<IProperty>();
        }

        protected Property(IProperty inParentProperty)
        {
            parentProperty = inParentProperty;
            childProperties = new List<IProperty>();
            if (parentProperty != null && !parentProperty.ChildProperties.Contains(this))
            {
                parentProperty.ChildProperties.Add(this);
            }
        }

        /// <summary>
        /// Sets the property locally with a fresh current timestamp.
        /// Use the two-argument overload when applying a remote/IPC update whose timestamp
        /// must be preserved for staleness and zero-timestamp arbitration (issue #79).
        /// </summary>
        public bool SetValue(object newValue) => SetValue(newValue, System.DateTime.Now.Ticks);

        public abstract bool SetValue(object newValue, long updatedTime);

        public abstract bool SetValueSilent(object newValue, long updatedTime);

        public abstract object GetValue();

        public abstract Task Sync();
    }
}
