using System.Globalization;
using ChingSerials.Core.Modbus;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Panels.Modbus;

public sealed partial class ModbusViewModel
{
    [RelayCommand]
    private void ToggleHexAddress() => HexAddressDisplay = !HexAddressDisplay;

    [RelayCommand]
    private void SelectMasterTab() => SelectedTabIndex = 0;

    [RelayCommand]
    private void SelectDecoderTab() => SelectedTabIndex = 1;

    [RelayCommand]
    private async Task ReadOnceAsync()
    {
        if (!TryValidateReadInputs(out var slaveId, out var fc, out var startAddr, out var qty, out var timeoutMs))
        {
            return;
        }

        ValidationError = string.Empty;
        await _workspace.ExecuteModbusTransactionAsync(
            (session, ct) => _workspace.Modbus.ReadOnceAsync(session, slaveId, fc, startAddr, qty, timeoutMs, ct));
    }

    [RelayCommand]
    private async Task TogglePollingAsync()
    {
        if (IsPolling)
        {
            await _workspace.Modbus.StopPollingAsync();
            return;
        }

        if (!TryValidateReadInputs(out var slaveId, out var fc, out var startAddr, out var qty, out var timeoutMs))
        {
            return;
        }

        ValidationError = string.Empty;
        var intervalMs = Math.Clamp(ToInt(PollIntervalMs, 1000), ModbusMasterEngine.MinPollIntervalMs, ModbusMasterEngine.MaxPollIntervalMs);
        await _workspace.StartModbusPollingAsync(slaveId, fc, startAddr, qty, intervalMs, timeoutMs);
    }

    [RelayCommand]
    private async Task WriteAsync()
    {
        if (!IsConnected)
        {
            ValidationError = _localization.GetString("Error_NotConnected");
            return;
        }

        if (IsManualTxBlocked)
        {
            ValidationError = _localization.GetString("Modbus_StatusLocked");
            return;
        }

        var slaveId = (byte)Math.Clamp(ToInt(SlaveId, 1), 0, 247);
        var timeoutMs = Math.Clamp(ToInt(TimeoutMs, 500), ModbusMasterEngine.MinTimeoutMs, ModbusMasterEngine.MaxTimeoutMs);
        var fc = SelectedWriteFunction is { } wf ? (ModbusFunctionCode)wf.Key : ModbusFunctionCode.WriteSingleRegister;

        if (!ModbusRegisterCodec.TryParseAddress(WriteAddressText, out var addr))
        {
            ValidationError = _localization.GetString("Modbus_InvalidAddressError");
            return;
        }

        var format = SelectedDataFormat is { } df ? (ModbusDataFormat)df.Key : ModbusDataFormat.UInt16;
        var order = SelectedByteOrder is { } bo ? (ModbusByteOrder)bo.Key : ModbusByteOrder.Abcd;

        switch (fc)
        {
            case ModbusFunctionCode.WriteSingleCoil:
                if (!ModbusRegisterCodec.TryParseSingleCoil(WriteValueText, out var coilVal))
                {
                    ValidationError = _localization.GetString("Modbus_InvalidCoilValueError");
                    return;
                }

                ValidationError = string.Empty;
                await _workspace.ExecuteModbusTransactionAsync(
                    (session, ct) => _workspace.Modbus.WriteSingleCoilAsync(session, slaveId, addr, coilVal, timeoutMs, ct));
                break;

            case ModbusFunctionCode.WriteSingleRegister:
                if (!ModbusRegisterCodec.TryParseSingleRegister(WriteValueText, format, out var regVal))
                {
                    ValidationError = _localization.GetString("Modbus_InvalidRegisterValueError");
                    return;
                }

                ValidationError = string.Empty;
                await _workspace.ExecuteModbusTransactionAsync(
                    (session, ct) => _workspace.Modbus.WriteSingleRegisterAsync(session, slaveId, addr, regVal, timeoutMs, ct));
                break;

            case ModbusFunctionCode.WriteMultipleCoils:
                if (!ModbusRegisterCodec.TryParseCoils(WriteValueText, out var coils))
                {
                    ValidationError = _localization.GetString("Modbus_InvalidCoilValueError");
                    return;
                }

                if (!ModbusRtuCodec.IsValidAddressRange(addr, coils.Length, ModbusRtuCodec.MaxWriteCoils))
                {
                    ValidationError = _localization.GetString("Modbus_AddressRangeOverflowError");
                    return;
                }

                ValidationError = string.Empty;
                await _workspace.ExecuteModbusTransactionAsync(
                    (session, ct) => _workspace.Modbus.WriteMultipleCoilsAsync(session, slaveId, addr, coils, timeoutMs, ct));
                break;

            case ModbusFunctionCode.WriteMultipleRegisters:
                if (!ModbusRegisterCodec.TryParseRegisters(WriteValueText, format, order, out var regs))
                {
                    ValidationError = _localization.GetString("Modbus_InvalidRegisterValueError");
                    return;
                }

                if (!ModbusRtuCodec.IsValidAddressRange(addr, regs.Length, ModbusRtuCodec.MaxWriteRegisters))
                {
                    ValidationError = _localization.GetString("Modbus_AddressRangeOverflowError");
                    return;
                }

                ValidationError = string.Empty;
                await _workspace.ExecuteModbusTransactionAsync(
                    (session, ct) => _workspace.Modbus.WriteMultipleRegistersAsync(session, slaveId, addr, regs, timeoutMs, ct));
                break;
        }
    }

    public async Task HandleRowWriteAsync(ModbusPointRowViewModel? row)
    {
        if (row is null || !row.CanWrite)
        {
            return;
        }

        if (row.IsCoil)
        {
            if (!CanExecuteMasterOp)
            {
                return;
            }

            var slaveId = (byte)Math.Clamp(ToInt(SlaveId, 1), 0, 247);
            var timeoutMs = Math.Clamp(ToInt(TimeoutMs, 500), ModbusMasterEngine.MinTimeoutMs, ModbusMasterEngine.MaxTimeoutMs);
            var nextState = !row.CoilState;
            var result = await _workspace.ExecuteModbusTransactionAsync(
                (session, ct) => _workspace.Modbus.WriteSingleCoilAsync(session, slaveId, row.Address, nextState, timeoutMs, ct));
            if (result is { Succeeded: true })
            {
                var offset = row.Address - _lastStartAddress;
                if (offset >= 0 && offset < _lastCoils.Length)
                {
                    _lastCoils[offset] = nextState;
                    UpdatePointRows();
                }
            }

            return;
        }

        // For Holding Registers, pre-fill the Quick Write section for immediate editing and sending.
        WriteAddressText = HexAddressDisplay
            ? string.Create(CultureInfo.InvariantCulture, $"0x{row.Address:X4}")
            : row.Address.ToString(CultureInfo.InvariantCulture);
        WriteValueText = row.ValueText;
        var targetWriteFc = Is32BitSelected
            ? ModbusFunctionCode.WriteMultipleRegisters
            : ModbusFunctionCode.WriteSingleRegister;
        SelectedWriteFunction = WriteFunctions.FirstOrDefault(item => item.Key == (byte)targetWriteFc) ?? SelectedWriteFunction;
    }

    private bool TryValidateReadInputs(
        out byte slaveId,
        out ModbusFunctionCode functionCode,
        out ushort startAddress,
        out ushort quantity,
        out int timeoutMs)
    {
        slaveId = (byte)Math.Clamp(ToInt(SlaveId, 1), 0, 247);
        functionCode = SelectedReadFunction is { } rf ? (ModbusFunctionCode)rf.Key : ModbusFunctionCode.ReadHoldingRegisters;
        timeoutMs = Math.Clamp(ToInt(TimeoutMs, 500), ModbusMasterEngine.MinTimeoutMs, ModbusMasterEngine.MaxTimeoutMs);
        startAddress = 0;
        quantity = 1;

        if (!IsConnected)
        {
            ValidationError = _localization.GetString("Error_NotConnected");
            return false;
        }

        if (IsManualTxBlocked)
        {
            ValidationError = _localization.GetString("Modbus_StatusLocked");
            return false;
        }

        if (slaveId == 0)
        {
            ValidationError = _localization.GetString("Modbus_BroadcastReadError");
            return false;
        }

        if (!ModbusRegisterCodec.TryParseAddress(StartAddressText, out startAddress))
        {
            ValidationError = _localization.GetString("Modbus_InvalidAddressError");
            return false;
        }

        var maxQty = ModbusRtuCodec.MaxQuantityFor(functionCode);
        var parsedQty = ToInt(Quantity, 10);
        if (parsedQty < 1 || parsedQty > maxQty)
        {
            ValidationError = _localization.Format("Modbus_InvalidQuantityErrorFormat", maxQty);
            return false;
        }

        if (!ModbusRtuCodec.IsValidAddressRange(startAddress, parsedQty, maxQty))
        {
            ValidationError = _localization.GetString("Modbus_AddressRangeOverflowError");
            return false;
        }

        quantity = (ushort)parsedQty;
        return true;
    }

    private void ApplyTransactionResult(ModbusTransactionResult result, ModbusMasterStatus status)
    {
        if (result.Succeeded && ModbusRtuCodec.IsReadFunction(result.FunctionCode))
        {
            _lastReadFunction = result.FunctionCode;
            _lastStartAddress = result.StartAddress;
            _lastRegisters = result.Registers;
            _lastCoils = result.Coils;
            UpdatePointRows();
        }

        StatusText = FormatStatusText(result, status);
    }

    private string FormatStatusText(ModbusTransactionResult result, ModbusMasterStatus status)
    {
        if (result.Succeeded)
        {
            return status.IsPolling
                ? _localization.Format("Modbus_StatusPollingFormat", result.ElapsedMs, status.SuccessCount, status.ErrorCount)
                : _localization.Format("Modbus_StatusOkFormat", result.ElapsedMs);
        }

        return result.ErrorKind switch
        {
            ModbusErrorKind.Timeout => _localization.Format("Modbus_StatusTimeoutFormat", result.ElapsedMs),
            ModbusErrorKind.CrcError => _localization.GetString("Modbus_StatusCrcError"),
            ModbusErrorKind.Exception => _localization.Format(
                "Modbus_StatusExceptionFormat",
                (byte)result.ExceptionCode,
                ModbusRtuCodec.FormatExceptionName(result.ExceptionCode)),
            ModbusErrorKind.InvalidResponse when result.ExpectedCount.HasValue && result.ActualCount.HasValue =>
                _localization.Format("Modbus_StatusInvalidResponseFormat", result.ExpectedCount.Value, result.ActualCount.Value),
            ModbusErrorKind.InvalidResponse => _localization.GetString("Modbus_StatusInvalidResponse"),
            ModbusErrorKind.InvalidRequest => _localization.GetString("Modbus_StatusInvalidRequest"),
            ModbusErrorKind.Cancelled => _localization.GetString("Modbus_StatusCancelled"),
            ModbusErrorKind.NotConnected => _localization.GetString("Error_NotConnected"),
            _ => _localization.GetString("Modbus_StatusError"),
        };
    }
}
