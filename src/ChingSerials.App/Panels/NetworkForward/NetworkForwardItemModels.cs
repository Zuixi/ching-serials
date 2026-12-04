using ChingSerials.Core.Forwarding;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Panels.NetworkForward;

/// <summary>
/// Observable projection of one persisted <see cref="ForwardRule"/> plus its live runtime snapshot.
/// Mutated in-place when only runtime state or counters change so active drag-reorder, focus, and
/// pointer hover states are preserved across throttled refreshes.
/// </summary>
public sealed partial class ForwardRuleListItem : ObservableObject
{
    [ObservableProperty]
    public partial ForwardRule Rule { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string ModeLabel { get; set; }

    [ObservableProperty]
    public partial string DirectionLabel { get; set; }

    [ObservableProperty]
    public partial bool IsBidirectional { get; set; }

    public bool IsRxOnly => !IsBidirectional;

    partial void OnIsBidirectionalChanged(bool value) => OnPropertyChanged(nameof(IsRxOnly));

    [ObservableProperty]
    public partial string StateLabel { get; set; }

    [ObservableProperty]
    public partial string StateTooltip { get; set; }

    [ObservableProperty]
    public partial bool IsFaulted { get; set; }

    [ObservableProperty]
    public partial string CountersText { get; set; }

    [ObservableProperty]
    public partial string DropText { get; set; }

    [ObservableProperty]
    public partial string DropTooltip { get; set; }

    [ObservableProperty]
    public partial bool HasDrop { get; set; }

    [ObservableProperty]
    public partial string SuppressedText { get; set; }

    [ObservableProperty]
    public partial string SuppressedTooltip { get; set; }

    [ObservableProperty]
    public partial bool HasSuppressed { get; set; }

    [ObservableProperty]
    public partial string InboundSuppressedText { get; set; }

    [ObservableProperty]
    public partial bool HasInboundSuppressed { get; set; }

    [ObservableProperty]
    public partial bool IsLanExposed { get; set; }

    [ObservableProperty]
    public partial string LanExposedTooltip { get; set; }

    [ObservableProperty]
    public partial bool CanCopyInterop { get; set; }

    [ObservableProperty]
    public partial string CopyInteropTooltip { get; set; }

    [ObservableProperty]
    public partial int? BoundPort { get; set; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial bool IsStartStopEnabled { get; set; }

    [ObservableProperty]
    public partial string StartStopText { get; set; }

    [ObservableProperty]
    public partial bool CanMoveUp { get; set; }

    [ObservableProperty]
    public partial bool CanMoveDown { get; set; }

    public ForwardRuleListItem(
        ForwardRule rule,
        string name,
        string modeLabel,
        string directionLabel,
        bool isBidirectional,
        string stateLabel,
        string stateTooltip,
        bool isFaulted,
        string countersText,
        string dropText,
        string dropTooltip,
        bool hasDrop,
        string suppressedText,
        string suppressedTooltip,
        bool hasSuppressed,
        string inboundSuppressedText,
        bool hasInboundSuppressed,
        bool isLanExposed,
        string lanExposedTooltip,
        bool canCopyInterop,
        string copyInteropTooltip,
        int? boundPort,
        bool isRunning,
        bool isStartStopEnabled,
        string startStopText,
        bool canMoveUp,
        bool canMoveDown)
    {
        Rule = rule;
        Name = name;
        ModeLabel = modeLabel;
        DirectionLabel = directionLabel;
        IsBidirectional = isBidirectional;
        StateLabel = stateLabel;
        StateTooltip = stateTooltip;
        IsFaulted = isFaulted;
        CountersText = countersText;
        DropText = dropText;
        DropTooltip = dropTooltip;
        HasDrop = hasDrop;
        SuppressedText = suppressedText;
        SuppressedTooltip = suppressedTooltip;
        HasSuppressed = hasSuppressed;
        InboundSuppressedText = inboundSuppressedText;
        HasInboundSuppressed = hasInboundSuppressed;
        IsLanExposed = isLanExposed;
        LanExposedTooltip = lanExposedTooltip;
        CanCopyInterop = canCopyInterop;
        CopyInteropTooltip = copyInteropTooltip;
        BoundPort = boundPort;
        IsRunning = isRunning;
        IsStartStopEnabled = isStartStopEnabled;
        StartStopText = startStopText;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
    }

    public string Id => Rule.Id;

    internal void ApplyFrom(ForwardRuleListItem source)
    {
        if (!Equals(Rule, source.Rule))
        {
            Rule = source.Rule;
        }

        Name = source.Name;
        ModeLabel = source.ModeLabel;
        DirectionLabel = source.DirectionLabel;
        IsBidirectional = source.IsBidirectional;
        StateLabel = source.StateLabel;
        StateTooltip = source.StateTooltip;
        IsFaulted = source.IsFaulted;
        CountersText = source.CountersText;
        DropText = source.DropText;
        DropTooltip = source.DropTooltip;
        HasDrop = source.HasDrop;
        SuppressedText = source.SuppressedText;
        SuppressedTooltip = source.SuppressedTooltip;
        HasSuppressed = source.HasSuppressed;
        InboundSuppressedText = source.InboundSuppressedText;
        HasInboundSuppressed = source.HasInboundSuppressed;
        IsLanExposed = source.IsLanExposed;
        LanExposedTooltip = source.LanExposedTooltip;
        CanCopyInterop = source.CanCopyInterop;
        CopyInteropTooltip = source.CopyInteropTooltip;
        BoundPort = source.BoundPort;
        IsRunning = source.IsRunning;
        IsStartStopEnabled = source.IsStartStopEnabled;
        StartStopText = source.StartStopText;
        CanMoveUp = source.CanMoveUp;
        CanMoveDown = source.CanMoveDown;
    }
}
