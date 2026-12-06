using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Blocks.Settings;

public enum SettingsSectionKind
{
    Appearance = 0,
    Interaction = 1,
    Storage = 2,
    Developer = 3,
    AiMcp = 4,
    About = 5,
}

public sealed partial class SettingsNavItem : ObservableObject
{
    public required SettingsSectionKind Kind { get; init; }

    public required string Glyph { get; init; }

    public bool ShowTopSeparator { get; init; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class SettingsOptionItem : ObservableObject
{
    public required string Key { get; init; }

    public string Glyph { get; init; } = string.Empty;

    public bool HasGlyph => !string.IsNullOrEmpty(Glyph);

    [ObservableProperty]
    public partial string Label { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class FontFamilyOptionItem : ObservableObject
{
    public required string Key { get; init; }

    public bool IsDefault => string.IsNullOrEmpty(Key);

    public bool IsUnavailable { get; init; }

    [ObservableProperty]
    public partial string Label { get; set; } = string.Empty;

    public override string ToString() => Label;
}
