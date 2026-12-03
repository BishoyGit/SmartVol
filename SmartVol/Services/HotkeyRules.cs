namespace SmartVol.Services;

public enum VolumeAction
{
    AppUp,
    AppDown,
    SystemUp,
    SystemDown,
}

/// <summary>A validated hotkey rule: main key + required modifier VKs.</summary>
public sealed record HotkeyRule(VolumeAction Action, int Key, int[] Modifiers);

/// <summary>Where a hotkey press was observed.</summary>
public enum InputSource
{
    KeyboardHook,
    RawInput,
}
