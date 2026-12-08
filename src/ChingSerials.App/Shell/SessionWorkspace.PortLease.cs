using System.Globalization;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

public sealed partial class SessionWorkspace
{
    private bool TryClaimReconnectPort(PortDescriptor matchedPort)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }
        }

        var leaseTitle = FormatLeaseTitle(matchedPort, Session.CurrentConfig);
        if (!_leaseRegistry.TryAcquire(matchedPort.PortName, TabId, leaseTitle, SessionState.Connecting, out var existingOwner))
        {
            NotifyPortConflict(matchedPort.PortName, existingOwner);
            return false;
        }

        lock (_stateLock)
        {
            _pendingReconnectLeasePort = matchedPort.PortName;
        }

        return true;
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (e.NewState is SessionState.Disconnected or SessionState.Reconnecting)
        {
            // A mid-step unplug must abort the sequence immediately instead of waiting out the
            // expectation timeout with manual TX still locked.
            StopInteractiveForReverseExclusionAsync().Forget();
        }

        switch (e.NewState)
        {
            case SessionState.Connecting:
                if (e.Port is { } connectingPort)
                {
                    _leaseRegistry.UpdateState(connectingPort.PortName, TabId, TabTitle, SessionState.Connecting);
                }

                break;

            case SessionState.Connected:
                if (e.Port is { } connectedPort)
                {
                    string? oldLeased;
                    string? pending;
                    lock (_stateLock)
                    {
                        oldLeased = _leasedPort;
                        pending = _pendingReconnectLeasePort;
                        _leasedPort = connectedPort.PortName;
                        _pendingReconnectLeasePort = null;
                    }

                    if (!string.IsNullOrWhiteSpace(oldLeased) && !AreSamePort(oldLeased, connectedPort.PortName))
                    {
                        _leaseRegistry.Release(oldLeased, TabId);
                    }

                    if (!string.IsNullOrWhiteSpace(pending)
                        && !AreSamePort(pending, connectedPort.PortName)
                        && !AreSamePort(pending, oldLeased))
                    {
                        _leaseRegistry.Release(pending, TabId);
                    }

                    _leaseRegistry.UpdateState(connectedPort.PortName, TabId, TabTitle, SessionState.Connected);
                }

                break;

            case SessionState.Reconnecting:
                string? fallbackPending;
                string? currentLeased;
                lock (_stateLock)
                {
                    fallbackPending = _pendingReconnectLeasePort;
                    _pendingReconnectLeasePort = null;
                    currentLeased = _leasedPort;
                }

                var targetPortName = e.Port?.PortName ?? currentLeased;
                if (!string.IsNullOrWhiteSpace(fallbackPending) && !AreSamePort(fallbackPending, targetPortName))
                {
                    _leaseRegistry.Release(fallbackPending, TabId);
                }

                if (!string.IsNullOrWhiteSpace(targetPortName))
                {
                    _leaseRegistry.UpdateState(targetPortName, TabId, TabTitle, SessionState.Reconnecting);
                }

                break;

            case SessionState.Disconnected:
                ApplyPendingDefaultSendLineEndingOnDisconnect();

                if (IsReleasedForFlash)
                {
                    // ADR-0011 §6.3: a tab released to an external flasher keeps its port lease so no
                    // other tab grabs the device while the flasher owns it. The lease is released on
                    // reconnect, manual user connect, or tab close.
                    lock (_stateLock)
                    {
                        _pendingReconnectLeasePort = null;
                    }

                    break;
                }

                lock (_stateLock)
                {
                    _leasedPort = null;
                    _pendingReconnectLeasePort = null;
                }

                _leaseRegistry.ReleaseAllForTab(TabId);
                break;
        }

        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyPortConflict(string portName, PortLeaseEntry existingOwner)
    {
        var ownerTitle = string.IsNullOrWhiteSpace(existingOwner.OwnerTabTitle)
            ? _localization.GetString("Tab_NewSessionTitle")
            : existingOwner.OwnerTabTitle;

        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_PortInUseTitle"),
            _localization.Format("Banner_PortInUseMessage", portName, ownerTitle),
            InfoBarSeverity.Warning,
            AllowRetryConnect: false,
            SwitchToTabId: existingOwner.OwnerTabId));
    }

    private static string FormatLeaseTitle(PortDescriptor port, SerialConfig config) =>
        string.Create(CultureInfo.InvariantCulture, $"{port.PortName} · {config.BaudRate}");

    private static bool AreSamePort(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            DeviceIdentityParser.NormalizePortName(left),
            DeviceIdentityParser.NormalizePortName(right),
            StringComparison.OrdinalIgnoreCase);
    }
}
