using System.Globalization;
using ChingSerials.Core.Modbus;

namespace ChingSerials.App.Panels.Modbus;

public sealed partial class ModbusViewModel
{
    private void UpdatePointRows()
    {
        var isCoil = ModbusRtuCodec.IsCoilFunction(_lastReadFunction);
        var nextRows = new List<ModbusPointRowViewModel>(isCoil ? _lastCoils.Length : _lastRegisters.Length);

        if (isCoil)
        {
            var canWrite = _lastReadFunction == ModbusFunctionCode.ReadCoils;
            var onLabel = _localization.GetString("Modbus_CoilOn");
            var offLabel = _localization.GetString("Modbus_CoilOff");

            for (var i = 0; i < _lastCoils.Length; i++)
            {
                var addr = unchecked((ushort)(_lastStartAddress + i));
                var state = _lastCoils[i];
                nextRows.Add(new ModbusPointRowViewModel(
                    addr,
                    FormatAddress(addr),
                    state ? "0xFF00" : "0x0000",
                    state ? onLabel : offLabel,
                    IsCoil: true,
                    CoilState: state,
                    CanWrite: canWrite));
            }
        }
        else
        {
            var format = SelectedDataFormat is { } df ? (ModbusDataFormat)df.Key : ModbusDataFormat.UInt16;
            var order = SelectedByteOrder is { } bo ? (ModbusByteOrder)bo.Key : ModbusByteOrder.Abcd;
            var step = ModbusRegisterCodec.RegisterStep(format);
            var canWrite = _lastReadFunction == ModbusFunctionCode.ReadHoldingRegisters;

            for (var i = 0; i < _lastRegisters.Length; i += step)
            {
                var addr = unchecked((ushort)(_lastStartAddress + i));
                var rawText = step == 2 && i + 1 < _lastRegisters.Length
                    ? string.Create(CultureInfo.InvariantCulture, $"0x{_lastRegisters[i]:X4} {_lastRegisters[i + 1]:X4}")
                    : string.Create(CultureInfo.InvariantCulture, $"0x{_lastRegisters[i]:X4}");
                var valText = ModbusRegisterCodec.FormatValue(_lastRegisters, i, format, order);
                nextRows.Add(new ModbusPointRowViewModel(
                    addr,
                    FormatAddress(addr),
                    rawText,
                    valText,
                    IsCoil: false,
                    CoilState: false,
                    CanWrite: canWrite && (step == 1 || i + 1 < _lastRegisters.Length)));
            }
        }

        // In-place differential update avoids full Clear()+Add() churn during polling.
        var shared = Math.Min(Points.Count, nextRows.Count);
        for (var i = 0; i < shared; i++)
        {
            if (Points[i] != nextRows[i])
            {
                Points[i] = nextRows[i];
            }
        }

        for (var i = shared; i < nextRows.Count; i++)
        {
            Points.Add(nextRows[i]);
        }

        while (Points.Count > nextRows.Count)
        {
            Points.RemoveAt(Points.Count - 1);
        }

        HasPoints = Points.Count > 0;
    }

    private string FormatAddress(ushort addr) =>
        HexAddressDisplay
            ? string.Create(CultureInfo.InvariantCulture, $"0x{addr:X4}")
            : addr.ToString(CultureInfo.InvariantCulture);

    private void RebuildLocalizedOptions()
    {
        var prevRead = SelectedReadFunction is { } rf ? (ModbusFunctionCode)rf.Key : ModbusFunctionCode.ReadHoldingRegisters;
        var prevWrite = SelectedWriteFunction is { } wf ? (ModbusFunctionCode)wf.Key : ModbusFunctionCode.WriteSingleRegister;
        var prevFormat = SelectedDataFormat is { } df ? (ModbusDataFormat)df.Key : ModbusDataFormat.UInt16;
        var prevOrder = SelectedByteOrder is { } bo ? (ModbusByteOrder)bo.Key : ModbusByteOrder.Abcd;

        _suppressPersistence = true;
        try
        {
            ReadFunctions.Clear();
            ReadFunctions.Add(new((byte)ModbusFunctionCode.ReadCoils, _localization.GetString("Modbus_Fc01ReadCoils")));
            ReadFunctions.Add(new((byte)ModbusFunctionCode.ReadDiscreteInputs, _localization.GetString("Modbus_Fc02ReadDiscreteInputs")));
            ReadFunctions.Add(new((byte)ModbusFunctionCode.ReadHoldingRegisters, _localization.GetString("Modbus_Fc03ReadHolding")));
            ReadFunctions.Add(new((byte)ModbusFunctionCode.ReadInputRegisters, _localization.GetString("Modbus_Fc04ReadInput")));

            WriteFunctions.Clear();
            WriteFunctions.Add(new((byte)ModbusFunctionCode.WriteSingleCoil, _localization.GetString("Modbus_Fc05WriteSingleCoil")));
            WriteFunctions.Add(new((byte)ModbusFunctionCode.WriteSingleRegister, _localization.GetString("Modbus_Fc06WriteSingleReg")));
            WriteFunctions.Add(new((byte)ModbusFunctionCode.WriteMultipleCoils, _localization.GetString("Modbus_Fc0FWriteMultiCoils")));
            WriteFunctions.Add(new((byte)ModbusFunctionCode.WriteMultipleRegisters, _localization.GetString("Modbus_Fc10WriteMultiRegs")));

            DataFormats.Clear();
            DataFormats.Add(new((byte)ModbusDataFormat.UInt16, _localization.GetString("Modbus_FormatUInt16")));
            DataFormats.Add(new((byte)ModbusDataFormat.Int16, _localization.GetString("Modbus_FormatInt16")));
            DataFormats.Add(new((byte)ModbusDataFormat.Hex16, _localization.GetString("Modbus_FormatHex16")));
            DataFormats.Add(new((byte)ModbusDataFormat.Binary16, _localization.GetString("Modbus_FormatBinary16")));
            DataFormats.Add(new((byte)ModbusDataFormat.UInt32, _localization.GetString("Modbus_FormatUInt32")));
            DataFormats.Add(new((byte)ModbusDataFormat.Int32, _localization.GetString("Modbus_FormatInt32")));
            DataFormats.Add(new((byte)ModbusDataFormat.Float32, _localization.GetString("Modbus_FormatFloat32")));

            ByteOrders.Clear();
            ByteOrders.Add(new((byte)ModbusByteOrder.Abcd, _localization.GetString("Modbus_OrderAbcd")));
            ByteOrders.Add(new((byte)ModbusByteOrder.Cdab, _localization.GetString("Modbus_OrderCdab")));
            ByteOrders.Add(new((byte)ModbusByteOrder.Badc, _localization.GetString("Modbus_OrderBadc")));
            ByteOrders.Add(new((byte)ModbusByteOrder.Dcba, _localization.GetString("Modbus_OrderDcba")));

            SelectedReadFunction = ReadFunctions.FirstOrDefault(x => x.Key == (byte)prevRead) ?? ReadFunctions[2];
            SelectedWriteFunction = WriteFunctions.FirstOrDefault(x => x.Key == (byte)prevWrite) ?? WriteFunctions[1];
            SelectedDataFormat = DataFormats.FirstOrDefault(x => x.Key == (byte)prevFormat) ?? DataFormats[0];
            SelectedByteOrder = ByteOrders.FirstOrDefault(x => x.Key == (byte)prevOrder) ?? ByteOrders[0];
        }
        finally
        {
            _suppressPersistence = false;
        }
    }
}
