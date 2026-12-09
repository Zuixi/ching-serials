using System.Globalization;
using ChingSerials.Core.Modbus;

namespace ChingSerials.App.Panels.Modbus;

public sealed partial class ModbusViewModel
{
    private void UpdatePointRows(bool forceRefreshLabels = false)
    {
        var isCoil = ModbusRtuCodec.IsCoilFunction(_lastReadFunction);
        var hexAddr = HexAddressDisplay;
        var rowIdx = 0;

        if (isCoil)
        {
            var canWrite = _lastReadFunction == ModbusFunctionCode.ReadCoils;
            var onLabel = _localization.GetString("Modbus_CoilOn");
            var offLabel = _localization.GetString("Modbus_CoilOff");

            for (var i = 0; i < _lastCoils.Length; i++, rowIdx++)
            {
                var addr = unchecked((ushort)(_lastStartAddress + i));
                var state = _lastCoils[i];

                // Skip all string/record allocations when an existing row is unchanged.
                if (!forceRefreshLabels
                    && rowIdx < Points.Count
                    && Points[rowIdx] is { IsCoil: true } existing
                    && existing.Address == addr
                    && existing.CoilState == state
                    && existing.CanWrite == canWrite
                    && existing.HexAddress == hexAddr)
                {
                    continue;
                }

                var row = new ModbusPointRowViewModel(
                    addr,
                    FormatAddress(addr),
                    state ? "0xFF00" : "0x0000",
                    state ? onLabel : offLabel,
                    IsCoil: true,
                    CoilState: state,
                    CanWrite: canWrite,
                    HexAddress: hexAddr);

                SetOrAppendPointRow(rowIdx, row);
            }
        }
        else
        {
            var format = SelectedDataFormat is { } df ? (ModbusDataFormat)df.Key : ModbusDataFormat.UInt16;
            var order = SelectedByteOrder is { } bo ? (ModbusByteOrder)bo.Key : ModbusByteOrder.Abcd;
            var step = ModbusRegisterCodec.RegisterStep(format);
            var canWrite = _lastReadFunction == ModbusFunctionCode.ReadHoldingRegisters;

            for (var i = 0; i < _lastRegisters.Length; i += step, rowIdx++)
            {
                var addr = unchecked((ushort)(_lastStartAddress + i));
                var hasSecond = step == 2 && i + 1 < _lastRegisters.Length;
                var raw0 = _lastRegisters[i];
                var raw1 = hasSecond ? _lastRegisters[i + 1] : (ushort)0;
                var rowCanWrite = canWrite && (step == 1 || hasSecond);

                // Compare raw words & display parameters before allocating any strings or records.
                if (!forceRefreshLabels
                    && rowIdx < Points.Count
                    && Points[rowIdx] is { IsCoil: false } existing
                    && existing.Address == addr
                    && existing.RawWord0 == raw0
                    && existing.RawWord1 == raw1
                    && existing.HasSecondWord == hasSecond
                    && existing.DataFormat == format
                    && existing.ByteOrder == order
                    && existing.CanWrite == rowCanWrite
                    && existing.HexAddress == hexAddr)
                {
                    continue;
                }

                var rawText = hasSecond
                    ? string.Create(CultureInfo.InvariantCulture, $"0x{raw0:X4} {raw1:X4}")
                    : string.Create(CultureInfo.InvariantCulture, $"0x{raw0:X4}");
                var valText = ModbusRegisterCodec.FormatValue(_lastRegisters, i, format, order);
                var row = new ModbusPointRowViewModel(
                    addr,
                    FormatAddress(addr),
                    rawText,
                    valText,
                    IsCoil: false,
                    CoilState: false,
                    CanWrite: rowCanWrite,
                    RawWord0: raw0,
                    RawWord1: raw1,
                    HasSecondWord: hasSecond,
                    DataFormat: format,
                    ByteOrder: order,
                    HexAddress: hexAddr);

                SetOrAppendPointRow(rowIdx, row);
            }
        }

        while (Points.Count > rowIdx)
        {
            Points.RemoveAt(Points.Count - 1);
        }

        HasPoints = Points.Count > 0;
    }

    private void SetOrAppendPointRow(int index, ModbusPointRowViewModel row)
    {
        if (index < Points.Count)
        {
            Points[index] = row;
        }
        else
        {
            Points.Add(row);
        }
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
