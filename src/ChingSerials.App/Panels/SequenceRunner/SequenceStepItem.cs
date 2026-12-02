using ChingSerials.App.Services;
using ChingSerials.Core.Automation;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Panels.SequenceRunner;

/// <summary>Semantic classification of a step's live execution badge.</summary>
public enum SequenceStatusKind
{
    None = 0,
    Passed,
    Failed,
    Waiting,
    Inactive,
}

/// <summary>
/// Observable card model for one <see cref="SequenceStep"/> plus its live execution badge.
/// </summary>
public sealed partial class SequenceStepItem : ObservableObject
{
    private SequenceStep _step;

    public SequenceStepItem(
        SequenceStep step,
        int number,
        string formatBadge,
        string expectationBadge,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(localization);

        _step = step;
        NumberText = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Name = string.IsNullOrWhiteSpace(step.Name)
            ? localization.GetString("SequenceStep_Unnamed")
            : step.Name;
        PayloadPreview = FormatPreview(step.Payload);
        FormatBadge = formatBadge;
        ExpectationBadge = expectationBadge;
        HasExpectation = expectationBadge.Length > 0;
        IsEnabled = step.IsEnabled;
        StatusText = string.Empty;
        HasStatus = false;
    }

    public event EventHandler? EnabledChanged;

    public SequenceStep Step => _step;

    public string NumberText { get; }

    public string Name { get; }

    public string PayloadPreview { get; }

    public string FormatBadge { get; }

    public string ExpectationBadge { get; }

    public bool HasExpectation { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>False while the runner owns the sequence, locking step mutations.</summary>
    [ObservableProperty]
    public partial bool IsEditable { get; set; } = true;

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool HasStatus { get; set; }

    /// <summary>Semantic class driving the theme-appropriate status pill color.</summary>
    [ObservableProperty]
    public partial SequenceStatusKind StatusKind { get; set; }

    /// <summary>Recomputes the live status pill from the latest runner snapshot.</summary>
    public void ApplyStatus(
        SequenceStepResult? result,
        bool isCurrent,
        bool isInFlight,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);

        if (result is { } value)
        {
            switch (value.State)
            {
                case SequenceStepState.Passed:
                    SetStatus(localization.Format("SequenceRunner_StatusPassFormat", value.ElapsedMs), SequenceStatusKind.Passed);
                    return;
                case SequenceStepState.FailedTimeout:
                    SetStatus(localization.GetString("SequenceRunner_StatusTimeout"), SequenceStatusKind.Failed);
                    return;
                case SequenceStepState.FailedQueueOverflow:
                    SetStatus(localization.GetString("SequenceRunner_StatusLostRx"), SequenceStatusKind.Failed);
                    return;
                case SequenceStepState.FailedTransport:
                    SetStatus(localization.GetString("SequenceRunner_StatusError"), SequenceStatusKind.Failed);
                    return;
                case SequenceStepState.Cancelled:
                    SetStatus(localization.GetString("SequenceRunner_StatusCancelled"), SequenceStatusKind.Inactive);
                    return;
                case SequenceStepState.Skipped:
                    SetStatus(localization.GetString("SequenceRunner_StatusSkipped"), SequenceStatusKind.Inactive);
                    return;
            }
        }

        if (isCurrent && isInFlight)
        {
            SetStatus(localization.GetString("SequenceRunner_StatusWait"), SequenceStatusKind.Waiting);
            return;
        }

        SetStatus(string.Empty, SequenceStatusKind.None);
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _step = _step with { IsEnabled = value };
        EnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetStatus(string text, SequenceStatusKind kind)
    {
        StatusText = text;
        HasStatus = kind != SequenceStatusKind.None;
        StatusKind = kind;
    }

    private static string FormatPreview(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return string.Empty;
        }

        var singleLine = payload
            .Replace("\r\n", "↵", StringComparison.Ordinal)
            .Replace("\n", "↵", StringComparison.Ordinal)
            .Replace("\r", "↵", StringComparison.Ordinal);

        return singleLine.Length <= 96 ? singleLine : string.Concat(singleLine.AsSpan(0, 93), "…");
    }
}
