using System.Globalization;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

public sealed partial class BusMonitorWorkspace
{
    // One lease per physical slot: A and B reconnect independently and must never release the
    // surviving slot's handle or name. ReleaseAllForTab runs only when the whole monitor stops.
    private string? _leasedPortA;
    private string? _leasedPortB;
    private string? _pendingPortA;
    private string? _pendingPortB;

    private void OnMonitorStateChanged(object? sender, BusMonitorStateChangedEventArgs e)
    {
        switch (e.NewState)
        {
            case BusMonitorState.Monitoring:
                AdoptConnectedSlot(BusChannelIds.ChannelA, e.StateA);
                AdoptConnectedSlot(BusChannelIds.ChannelB, e.StateB);
                break;

            case BusMonitorState.DegradedReconnecting:
                HandleDegradedSlot(BusChannelIds.ChannelA, e.StateA);
                HandleDegradedSlot(BusChannelIds.ChannelB, e.StateB);
                break;

            case BusMonitorState.Disconnected:
                ReleaseAllSlots();
                break;

            default:
                UpdateConnectingLeases(e);
                break;
        }

        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool TryAcquireSlot(byte channelId, PortDescriptor port, ref string? leasedField)
    {
        var leaseTitle = FormatLeaseTitle(port);
        if (!_leaseRegistry.TryAcquire(port.PortName, TabId, leaseTitle, SessionState.Connecting, out var existingOwner))
        {
            NotifyPortConflict(port.PortName, existingOwner);
            return false;
        }

        lock (_stateLock)
        {
            leasedField = port.PortName;
            if (channelId == BusChannelIds.ChannelA)
            {
                _pendingPortA = null;
            }
            else
            {
                _pendingPortB = null;
            }
        }

        return true;
    }

    private void ReleaseSlot(byte channelId, string? portName, ref string? leasedField)
    {
        string? owned;
        lock (_stateLock)
        {
            owned = leasedField;
            leasedField = null;
            if (channelId == BusChannelIds.ChannelA)
            {
                _pendingPortA = null;
            }
            else
            {
                _pendingPortB = null;
            }
        }

        var name = string.IsNullOrWhiteSpace(owned) ? portName : owned;
        if (!string.IsNullOrWhiteSpace(name))
        {
            _leaseRegistry.Release(name, TabId);
        }
    }

    private void ReleaseAllSlots()
    {
        lock (_stateLock)
        {
            _leasedPortA = null;
            _leasedPortB = null;
            _pendingPortA = null;
            _pendingPortB = null;
        }

        _leaseRegistry.ReleaseAllForTab(TabId);
    }

    private bool TryClaimReconnectPort(byte channelId, PortDescriptor candidate)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            // A reconnecting slot must never grab the port the survivor still owns.
            var survivor = channelId == BusChannelIds.ChannelA ? _leasedPortB : _leasedPortA;
            if (AreSamePort(survivor, candidate.PortName))
            {
                return false;
            }
        }

        var leaseTitle = FormatLeaseTitle(candidate);
        if (!_leaseRegistry.TryAcquire(candidate.PortName, TabId, leaseTitle, SessionState.Connecting, out var existingOwner))
        {
            NotifyPortConflict(candidate.PortName, existingOwner);
            return false;
        }

        lock (_stateLock)
        {
            if (channelId == BusChannelIds.ChannelA)
            {
                _pendingPortA = candidate.PortName;
            }
            else
            {
                _pendingPortB = candidate.PortName;
            }
        }

        return true;
    }

    private void ReleaseReconnectPort(byte channelId, string portName)
    {
        string? pending;
        lock (_stateLock)
        {
            pending = channelId == BusChannelIds.ChannelA ? _pendingPortA : _pendingPortB;
            if (!AreSamePort(pending, portName))
            {
                return;
            }

            if (channelId == BusChannelIds.ChannelA)
            {
                _pendingPortA = null;
            }
            else
            {
                _pendingPortB = null;
            }
        }

        _leaseRegistry.Release(portName, TabId);
    }

    private void AdoptConnectedSlot(byte channelId, SessionState state)
    {
        if (state != SessionState.Connected)
        {
            return;
        }

        var current = channelId == BusChannelIds.ChannelA
            ? MonitorSession.CurrentPortA?.PortName
            : MonitorSession.CurrentPortB?.PortName;
        if (string.IsNullOrWhiteSpace(current))
        {
            return;
        }

        string? previous;
        lock (_stateLock)
        {
            if (channelId == BusChannelIds.ChannelA)
            {
                previous = _leasedPortA;
                _leasedPortA = current;
                _pendingPortA = null;
            }
            else
            {
                previous = _leasedPortB;
                _leasedPortB = current;
                _pendingPortB = null;
            }
        }

        // A promoted reconnect candidate replaces any distinct name this slot previously held.
        if (!string.IsNullOrWhiteSpace(previous) && !AreSamePort(previous, current))
        {
            _leaseRegistry.Release(previous, TabId);
        }

        _leaseRegistry.UpdateState(current, TabId, TabTitle, SessionState.Connected);
    }

    private void HandleDegradedSlot(byte channelId, SessionState state)
    {
        if (state == SessionState.Connected)
        {
            // A slot that reconnects first while the peer is still Reconnecting must be promoted
            // from _pendingPortX to _leasedPortX so the survivor collision check sees it.
            AdoptConnectedSlot(channelId, state);
            return;
        }

        string? oldLease;
        string? pending;
        lock (_stateLock)
        {
            if (channelId == BusChannelIds.ChannelA)
            {
                oldLease = _leasedPortA;
                pending = _pendingPortA;
                _leasedPortA = null;
            }
            else
            {
                oldLease = _leasedPortB;
                pending = _pendingPortB;
                _leasedPortB = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(oldLease) && !AreSamePort(oldLease, pending))
        {
            _leaseRegistry.Release(oldLease, TabId);
        }

        if (!string.IsNullOrWhiteSpace(pending))
        {
            _leaseRegistry.UpdateState(pending, TabId, TabTitle, SessionState.Reconnecting);
        }
    }

    private void UpdateConnectingLeases(BusMonitorStateChangedEventArgs e)
    {
        UpdateSlotLeaseState(_leasedPortA, e.StateA);
        UpdateSlotLeaseState(_leasedPortB, e.StateB);
        UpdateSlotLeaseState(_pendingPortA, SessionState.Connecting);
        UpdateSlotLeaseState(_pendingPortB, SessionState.Connecting);
    }

    private void UpdateSlotLeaseState(string? portName, SessionState state)
    {
        if (string.IsNullOrWhiteSpace(portName) || state == SessionState.Disconnected)
        {
            return;
        }

        _leaseRegistry.UpdateState(portName, TabId, TabTitle, state);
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

    private string FormatLeaseTitle(PortDescriptor port)
    {
        var config = SharedOrChannelAConfig;
        return string.Create(CultureInfo.InvariantCulture, $"{port.PortName} · {config.BaudRate}");
    }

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
