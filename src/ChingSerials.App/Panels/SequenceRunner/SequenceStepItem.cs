using ChingSerials.App.Services;
using ChingSerials.Core.Automation;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Panels.SequenceRunner;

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

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool HasStatus { get; set; }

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
                    SetStatus(localization.Format("SequenceRunner_StatusPassFormat", value.ElapsedMs), visible: true);
                    return;
                case SequenceStepState.FailedTimeout:
                    SetStatus(localization.GetString("SequenceRunner_StatusTimeout"), visible: true);
                    return;
                case SequenceStepState.FailedQueueOverflow:
                    SetStatus(localization.GetString("SequenceRunner_StatusLostRx"), visible: true);
                    return;
                case SequenceStepState.FailedTransport:
                    SetStatus(localization.GetString("SequenceRunner_StatusError"), visible: true);
                    return;
                case SequenceStepState.Cancelled:
                    SetStatus(localization.GetString("SequenceRunner_StatusCancelled"), visible: true);
                    return;
                case SequenceStepState.Skipped:
                    SetStatus(localization.GetString("SequenceRunner_StatusSkipped"), visible: true);
                    return;
            }
        }

        if (isCurrent && isInFlight)
        {
            SetStatus(localization.GetString("SequenceRunner_StatusWait"), visible: true);
            return;
        }

        SetStatus(string.Empty, visible: false);
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _step = _step with { IsEnabled = value };
        EnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetStatus(string text, bool visible)
    {
        StatusText = text;
        HasStatus = visible;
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
