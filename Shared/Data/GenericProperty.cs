using Shared.Constants;
using Shared.Enums;
using Shared.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Foundation.Collections;

namespace Shared.Data
{
    /// <summary>
    /// Contains value for something, like the TDP, or OSD level.
    /// </summary>
    /// <typeparam name="ValueType">Type of that value. Int or bool or what so ever.</typeparam>
    public abstract class GenericProperty<ValueType> : FunctionalProperty
    {
        protected ValueType value;
        public ValueType Value
        {
            get { return value; }
        }

        private long lastUpdatedTime;

        /// <summary>
        /// The last time this property was updated.
        /// </summary>
        public override long UpdatedTime => lastUpdatedTime;

        public static implicit operator ValueType(GenericProperty<ValueType> property)
        {
            return property.Value;
        }

        public static bool operator ==(GenericProperty<ValueType> left, ValueType right)
        {
            // Handle null cases
            if (ReferenceEquals(left, null))
            {
                return ReferenceEquals(right, null);
            }

            // If left is not null, then call its Equals method
            return left.Equals(right);
        }

        public static bool operator ==(ValueType left, GenericProperty<ValueType> right)
        {
            // Handle null cases
            if (ReferenceEquals(right, null))
            {
                return ReferenceEquals(left, null);
            }

            return right.Equals(left);
        }

        public static bool operator ==(GenericProperty<ValueType> left, GenericProperty<ValueType> right)
        {
            // Handle null cases
            if (ReferenceEquals(left, null))
            {
                return ReferenceEquals(right, null);
            }

            // If left is not null, then call its Equals method
            return left.Equals(right);
        }

        public static bool operator !=(GenericProperty<ValueType> left, ValueType right)
        {
            return !(left == right);
        }

        public static bool operator !=(ValueType left, GenericProperty<ValueType> right)
        {
            return !(right == left);
        }

        public static bool operator !=(GenericProperty<ValueType> left, GenericProperty<ValueType> right)
        {
            return !(left == right);
        }

        // Override the Equals method
        public override bool Equals(object obj)
        {
            if (obj is GenericProperty<ValueType> other)
            {
                return EqualityComparer<ValueType>.Default.Equals(value, other.value);
            }

            if (obj is ValueType otherValue)
            {
                return EqualityComparer<ValueType>.Default.Equals(value, otherValue);
            }

            return false;
        }

        // Override GetHashCode (required when overriding Equals)
        public override int GetHashCode()
        {
            return value != null ? value.GetHashCode() : 0;
        }

        public override string ToString()
        {
            return value?.ToString() ?? string.Empty;
        }

        public GenericProperty(ValueType inValue) : base()
        {
            value = inValue;
            lastUpdatedTime = 0L;
        }

        public GenericProperty(ValueType inValue, IProperty inParentProperty) : base(inParentProperty)
        {
            value = inValue;
            lastUpdatedTime = 0L;
        }

        public GenericProperty(ValueType inValue, IProperty inParentProperty, Function inFunction) : base(inParentProperty, inFunction)
        {
            value = inValue;
            lastUpdatedTime = 0L;
        }

        public override ValueSet AddValueSetContent(in ValueSet inValueSet)
        {
            if (TypeHelper.IsStruct<ValueType>())
            {
                inValueSet.Add(nameof(Content), XmlHelper.ToXMLString(Value, true));
                Logger.Debug($"Add ValueSet struct content {inValueSet[nameof(Content)]}");
            }
            else if (typeof(ValueType) == typeof(List<int>))
            {
                var list = (List<int>)(object)Value;
                inValueSet.Add(nameof(Content), string.Join(StringConstants.COMMA, list));
                Logger.Debug($"Add ValueSet list content {inValueSet[nameof(Content)]}");
            }
            else if (typeof(ValueType) == typeof(List<string>))
            {
                var list = (List<string>)(object)Value;
                inValueSet.Add(nameof(Content), string.Join(StringConstants.COMMA, list));
                Logger.Debug($"Add ValueSet string list content {inValueSet[nameof(Content)]}");
            }
            else
            {
                inValueSet.Add(nameof(Content), Value);
                Logger.Debug($"Add ValueSet content {inValueSet[nameof(Content)]}");
            }
            inValueSet.Add(nameof(UpdatedTime), lastUpdatedTime);
            return inValueSet;
        }

        protected bool SetValue(ValueType newValue, long updatedTime)
        {
            // Treat 0 as "no info" — fall through to "now" coercion ONLY when we
            // also lack a real prior timestamp. Otherwise reject as stale: the
            // sender's UpdatedTime=0 means either "field dropped in transit" or
            // "BatchGet snapshot of a property the helper never explicitly set
            // since boot." If we already have a real timestamp from a prior
            // SyncToRemote update, that update was authoritative — don't let a
            // racing BatchGet response clobber it (issue #79: VID:PID emptied
            // out / controllers shown "detached" because helper's BatchGet
            // snapshotted the property at its default-zero UpdatedTime before
            // the post-init SyncToRemote landed at the widget).
            // Staleness + "no info" (UpdatedTime==0, issue #79) arbitration is decoupled into
            // PropertyUpdateArbiter so the rules are unit-testable without a ValueSet-coupled
            // property instance. Behavior is unchanged; on success `updatedTime` is set to the
            // timestamp to record (coerced to now for the fresh zero-stamped case).
            if (!PropertyUpdateArbiter.TryResolveTimestamp(lastUpdatedTime, updatedTime, out updatedTime))
            {
                Logger.Debug($"Skip value {newValue} of {Function}: rejected by timestamp arbiter (incoming stale or zero-with-prior; last={lastUpdatedTime}).");
                return false;
            }

            if (EqualityComparer<ValueType>.Default.Equals(value, newValue))
            {
                Logger.Debug($"Skip value {newValue} of {Function} because it equals to current value.");
                lastUpdatedTime = updatedTime;
                return true;
            }

            if (typeof(ValueType) == typeof(List<int>))
            {
                var currentListValue = (List<int>)(object)Value;
                var newListValue = (List<int>)(object)newValue;
                bool identical = currentListValue != null && newListValue != null
                    && currentListValue.Count == newListValue.Count;

                if (identical)
                {
                    for (var i = 0; i < currentListValue.Count; i++)
                    {
                        if (currentListValue[i] != newListValue[i])
                        {
                            identical = false;
                            break;
                        }
                    }
                }

                if (identical)
                {
                    Logger.Debug($"Skip value list of {Function} because it equals to current value.");
                    lastUpdatedTime = updatedTime;
                    return true;
                }
            }

            if (typeof(ValueType) == typeof(List<string>))
            {
                var currentListValue = (List<string>)(object)Value;
                var newListValue = (List<string>)(object)newValue;
                bool identical = currentListValue != null && newListValue != null
                    && currentListValue.Count == newListValue.Count;

                if (identical)
                {
                    for (var i = 0; i < currentListValue.Count; i++)
                    {
                        if (currentListValue[i] != newListValue[i])
                        {
                            identical = false;
                            break;
                        }
                    }
                }

                if (identical)
                {
                    Logger.Debug($"Skip value string list of {Function} because it equals to current value.");
                    lastUpdatedTime = updatedTime;
                    return true;
                }
            }

            lastUpdatedTime = updatedTime;
            value = newValue;
            NotifyPropertyChanged(nameof(Value));
            return true;
        }

        /// <summary>
        /// Sets the value without triggering NotifyPropertyChanged.
        /// Use this for batch sync to avoid echoing values back to the sender.
        /// </summary>
        protected bool SetValueSilent(ValueType newValue, long updatedTime)
        {
            if (!PropertyUpdateArbiter.TryResolveTimestamp(lastUpdatedTime, updatedTime, out updatedTime))
            {
                return false;
            }

            lastUpdatedTime = updatedTime;
            value = newValue;
            // No NotifyPropertyChanged - silent update
            return true;
        }

        private bool TryConvertValue(object newValue, out ValueType converted)
        {
            if (newValue is ValueType correctValueType)
            {
                converted = correctValueType;
                return true;
            }
            if (newValue == null && !typeof(ValueType).IsValueType)
            {
                converted = default;
                return true;
            }
            if (TypeHelper.IsStruct<ValueType>() && newValue is string structStringValue)
            {
                converted = XmlHelper.FromXMLString<ValueType>(structStringValue);
                return true;
            }
            if (typeof(ValueType) == typeof(List<int>) && newValue is string listIntStringValue)
            {
                var parsed = new List<int>();
                if (!string.IsNullOrWhiteSpace(listIntStringValue))
                {
                    foreach (var part in listIntStringValue.Split(StringConstants.COMMA.ToCharArray(), StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (int.TryParse(part.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int item))
                            parsed.Add(item);
                    }
                }
                converted = (ValueType)(object)parsed;
                return true;
            }
            if (typeof(ValueType) == typeof(List<string>) && newValue is string listStringValue)
            {
                var parsed = string.IsNullOrEmpty(listStringValue)
                    ? new List<string>()
                    : listStringValue.Split(StringConstants.COMMA.ToCharArray()).ToList();
                converted = (ValueType)(object)parsed;
                return true;
            }
            if (typeof(ValueType) == typeof(bool) && newValue is string boolStringValue)
            {
                if (bool.TryParse(boolStringValue, out bool parsedBool))
                {
                    converted = (ValueType)(object)parsedBool;
                    return true;
                }
                Logger.Error($"Can't parse '{boolStringValue}' as Boolean for property {Function}");
                converted = default;
                return false;
            }
            if (typeof(ValueType) == typeof(int) && newValue is string intStringValue)
            {
                if (int.TryParse(intStringValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedInt))
                {
                    converted = (ValueType)(object)parsedInt;
                    return true;
                }
                Logger.Error($"Can't parse '{intStringValue}' as Int32 for property {Function}");
                converted = default;
                return false;
            }
            if (typeof(ValueType) == typeof(double) && newValue is string doubleStringValue)
            {
                if (double.TryParse(doubleStringValue, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double parsedDouble))
                {
                    converted = (ValueType)(object)parsedDouble;
                    return true;
                }
                Logger.Error($"Can't parse '{doubleStringValue}' as Double for property {Function}");
                converted = default;
                return false;
            }
            if (typeof(ValueType) == typeof(float) && newValue is string floatStringValue)
            {
                if (float.TryParse(floatStringValue, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float parsedFloat))
                {
                    converted = (ValueType)(object)parsedFloat;
                    return true;
                }
                Logger.Error($"Can't parse '{floatStringValue}' as Single for property {Function}");
                converted = default;
                return false;
            }
            Logger.Error($"Can't convert value {newValue} of type {newValue?.GetType().Name ?? "null"} to property type {typeof(ValueType).Name}");
            converted = default;
            return false;
        }

        public override bool SetValue(object newValue, long updatedTime)
        {
            if (!TryConvertValue(newValue, out ValueType myTypeValue))
            {
                return false;
            }

            // Preserve explicit updatedTime (including 0 from remote BatchGet snapshots) so
            // PropertyUpdateArbiter.TryResolveTimestamp can enforce Issue #79 zero-timestamp rejection.
            // Local callers without a timestamp use Property.SetValue(object), which stamps Now.Ticks.
            return SetValue(myTypeValue, updatedTime);
        }

        public override object GetValue()
        {
            try
            {
                return Value;
            }
            catch (Exception e)
            {
                Logger.Error($"Exception {e} while trying to get {Function} value.");
                return null;
            }
        }

        /// <summary>
        /// Sets the value without triggering NotifyPropertyChanged.
        /// Use this when syncing values from hardware to avoid re-applying them.
        /// </summary>
        public virtual void SetValueSilent(ValueType newValue)
        {
            value = newValue;
            lastUpdatedTime = DateTime.Now.Ticks;
            Logger.Debug($"Silent set {Function} to {newValue}");
        }

        /// <summary>
        /// Sets the value without triggering NotifyPropertyChanged (object overload with type conversion).
        /// Use this when syncing values during Sync() to avoid sending the value back.
        /// </summary>
        public override bool SetValueSilent(object newValue, long updatedTime)
        {
            if (!PropertyUpdateArbiter.TryResolveTimestamp(lastUpdatedTime, updatedTime, out updatedTime))
            {
                Logger.Debug($"Skip silent set value {newValue} of {Function}: rejected by timestamp arbiter (last={lastUpdatedTime}).");
                return false;
            }

            if (!TryConvertValue(newValue, out ValueType myTypeValue))
            {
                return false;
            }

            value = myTypeValue;
            lastUpdatedTime = updatedTime;
            Logger.Debug($"Silent set {Function} to {myTypeValue}");
            return true;
        }

        /// <summary>
        /// Forces the value to be set and sent to the other side, even if it equals the current value.
        /// Use this when loading profile values to ensure the hardware state is synchronized.
        /// </summary>
        public bool ForceSetValue(ValueType newValue)
        {
            var updatedTime = DateTime.Now.Ticks;
            lastUpdatedTime = updatedTime;

            // Always update the value - ForceSetValue should force the full value update
            // This is important for structs where equality may not include all fields (e.g., RunningGame.IconPath)
            bool wasEqual = EqualityComparer<ValueType>.Default.Equals(value, newValue);
            value = newValue;

            if (wasEqual)
            {
                Logger.Info($"Force sending {Function} value to remote (equality unchanged but value updated)");
            }

            NotifyPropertyChanged(nameof(Value));
            return true;
        }
    }
}
