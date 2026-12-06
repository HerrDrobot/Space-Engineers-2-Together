using System;
using System.Reflection;
using Keen.VRage.DCS.Components;

namespace SE2Together.Session;

/// <summary>
/// Type-checked reflection adapter for internal Keen.Game2.TickManagementComponent.PauseWhenInMenu (bool field).
/// </summary>
public sealed class TickManagementAdapter
{
    public const string TargetTypeName = "Keen.Game2.TickManagementComponent, SpaceEngineers2";
    public const string PauseWhenInMenuFieldName = "PauseWhenInMenu";

    public Type? ComponentType { get; }
    public FieldInfo? PauseWhenInMenuField { get; }

    public bool IsBound => ComponentType is not null && PauseWhenInMenuField is not null;

    public TickManagementAdapter()
    {
        ComponentType = Type.GetType(TargetTypeName, throwOnError: false);
        FieldInfo? field = ComponentType?.GetField(
            PauseWhenInMenuFieldName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        if (field is not null && field.FieldType == typeof(bool))
        {
            PauseWhenInMenuField = field;
        }
    }

    public object? TryFindInEntity(Entity entity)
    {
        if (!IsBound || entity is null)
        {
            return null;
        }

        foreach (Component comp in entity.Components)
        {
            if (ComponentType!.IsInstanceOfType(comp))
            {
                return comp;
            }
        }

        return null;
    }

    public bool TryGetPauseWhenInMenu(object component, out bool currentValue)
    {
        currentValue = false;
        if (!IsBound || component is null || !ComponentType!.IsInstanceOfType(component))
        {
            return false;
        }

        if (PauseWhenInMenuField!.GetValue(component) is bool value)
        {
            currentValue = value;
            return true;
        }

        return false;
    }

    public bool TrySetPauseWhenInMenu(object component, bool newValue, out bool previousValue)
    {
        previousValue = false;
        if (!TryGetPauseWhenInMenu(component, out previousValue))
        {
            return false;
        }

        PauseWhenInMenuField!.SetValue(component, newValue);
        return true;
    }
}
