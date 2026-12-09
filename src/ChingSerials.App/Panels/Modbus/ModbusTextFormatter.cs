using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ChingSerials.App.Services;
using ChingSerials.Core.Modbus;

namespace ChingSerials.App.Panels.Modbus;

/// <summary>
/// App-layer localized formatter for structured <see cref="ModbusDecodedFrame"/> and
/// <see cref="ModbusExceptionCode"/> values. Keeps <c>ChingSerials.Core.Modbus</c> free of
/// display string allocations and guarantees full localization across languages.
/// </summary>
internal static class ModbusTextFormatter
{
    public static string FormatExceptionName(ILocalizationService localization, ModbusExceptionCode code) =>
        code switch
        {
            ModbusExceptionCode.IllegalFunction => localization.GetString("Modbus_Ex01"),
            ModbusExceptionCode.IllegalDataAddress => localization.GetString("Modbus_Ex02"),
            ModbusExceptionCode.IllegalDataValue => localization.GetString("Modbus_Ex03"),
            ModbusExceptionCode.SlaveDeviceFailure => localization.GetString("Modbus_Ex04"),
            ModbusExceptionCode.Acknowledge => localization.GetString("Modbus_Ex05"),
            ModbusExceptionCode.SlaveDeviceBusy => localization.GetString("Modbus_Ex06"),
            ModbusExceptionCode.MemoryParityError => localization.GetString("Modbus_Ex08"),
            ModbusExceptionCode.GatewayPathUnavailable => localization.GetString("Modbus_Ex0A"),
            ModbusExceptionCode.GatewayTargetFailedToRespond => localization.GetString("Modbus_Ex0B"),
            _ => localization.GetString("Modbus_ExUnknown"),
        };

    public static string FormatFrameSummary(ILocalizationService localization, ModbusDecodedFrame frame)
    {
        switch (frame.Kind)
        {
            case ModbusFrameKind.InvalidCrc:
                return localization.Format(
                    "Modbus_SummaryCrcMismatchFormat",
                    frame.ActualCrc,
                    frame.ExpectedCrc,
                    frame.RawBytes.Length);

            case ModbusFrameKind.Exception:
                {
                    var baseFc = (byte)(frame.FunctionCodeRaw & 0x7F);
                    return localization.Format(
                        "Modbus_SummaryExceptionFormat",
                        baseFc,
                        (byte)frame.ExceptionCode,
                        FormatExceptionName(localization, frame.ExceptionCode));
                }

            case ModbusFrameKind.Unsupported:
                return localization.Format(
                    "Modbus_SummaryUnsupportedFormat",
                    frame.FunctionCodeRaw,
                    frame.RawBytes.Length);

            case ModbusFrameKind.Malformed:
                if (frame.FunctionCodeRaw == (byte)ModbusFunctionCode.WriteSingleCoil
                    && frame.StartAddress.HasValue
                    && frame.RawBytes.Length >= 6)
                {
                    var rawVal = BinaryPrimitives.ReadUInt16BigEndian(frame.RawBytes.AsSpan(4, 2));
                    return localization.Format(
                        "Modbus_SummaryInvalidCoilValueFormat",
                        frame.StartAddress.Value,
                        rawVal);
                }

                return localization.Format(
                    "Modbus_SummaryMalformedFormat",
                    frame.FunctionCodeRaw,
                    frame.RawBytes.Length);
        }

        var kindTag = frame.Kind == ModbusFrameKind.Request
            ? localization.GetString("Modbus_KindReq")
            : localization.GetString("Modbus_KindResp");
        var payloadText = FormatValidPayload(localization, frame);
        return string.Create(CultureInfo.InvariantCulture, $"{kindTag} · {payloadText}");
    }

    private static string FormatValidPayload(ILocalizationService localization, ModbusDecodedFrame frame)
    {
        var fc = (ModbusFunctionCode)frame.FunctionCodeRaw;
        return fc switch
        {
            ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs =>
                frame.Kind == ModbusFrameKind.Request
                    ? string.Create(CultureInfo.InvariantCulture, $"FC{frame.FunctionCodeRaw:X2} @0x{frame.StartAddress ?? 0:X4} ×{frame.Quantity ?? 0}")
                    : FormatCoilResponse(frame),

            ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters =>
                frame.Kind == ModbusFrameKind.Request
                    ? string.Create(CultureInfo.InvariantCulture, $"FC{frame.FunctionCodeRaw:X2} @0x{frame.StartAddress ?? 0:X4} ×{frame.Quantity ?? 0}")
                    : FormatRegisterList(frame.FunctionCodeRaw, frame.StartAddress, frame.Registers),

            ModbusFunctionCode.WriteSingleCoil =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"FC05 @0x{frame.StartAddress ?? 0:X4} = {(frame.Coils.Length > 0 && frame.Coils[0] ? localization.GetString("Modbus_CoilOn") : localization.GetString("Modbus_CoilOff"))} ({(frame.Coils.Length > 0 && frame.Coils[0] ? "0xFF00" : "0x0000")})"),

            ModbusFunctionCode.WriteSingleRegister =>
                frame.Registers.Length > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"FC06 @0x{frame.StartAddress ?? 0:X4} = {frame.Registers[0]} (0x{frame.Registers[0]:X4})")
                    : string.Create(CultureInfo.InvariantCulture, $"FC06 @0x{frame.StartAddress ?? 0:X4}"),

            ModbusFunctionCode.WriteMultipleCoils =>
                string.Create(CultureInfo.InvariantCulture, $"FC0F @0x{frame.StartAddress ?? 0:X4} ×{frame.Quantity ?? 0}"),

            ModbusFunctionCode.WriteMultipleRegisters =>
                frame.Kind == ModbusFrameKind.Request && frame.Registers.Length > 0
                    ? FormatRegisterList(frame.FunctionCodeRaw, frame.StartAddress, frame.Registers)
                    : string.Create(CultureInfo.InvariantCulture, $"FC10 @0x{frame.StartAddress ?? 0:X4} ×{frame.Quantity ?? 0}"),

            _ => string.Create(CultureInfo.InvariantCulture, $"FC{frame.FunctionCodeRaw:X2} · {frame.RawBytes.Length}B"),
        };
    }

    private static string FormatRegisterList(byte fcRaw, ushort? startAddr, ushort[] regs)
    {
        var sb = new StringBuilder(64);
        sb.Append(CultureInfo.InvariantCulture, $"FC{fcRaw:X2}");
        if (startAddr.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" @0x{startAddr.Value:X4}");
        }

        sb.Append(" [");
        var preview = Math.Min(regs.Length, 6);
        for (var i = 0; i < preview; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(regs[i].ToString(CultureInfo.InvariantCulture));
        }

        if (regs.Length > preview)
        {
            sb.Append(CultureInfo.InvariantCulture, $", … ({regs.Length})");
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static string FormatCoilResponse(ModbusDecodedFrame frame)
    {
        var sb = new StringBuilder(64);
        sb.Append(CultureInfo.InvariantCulture, $"FC{frame.FunctionCodeRaw:X2}");
        if (frame.StartAddress.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" @0x{frame.StartAddress.Value:X4}");
        }

        if (!frame.Quantity.HasValue && frame.RawBytes.Length >= 3)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({frame.RawBytes[2]}B)");
        }

        sb.Append(" [");
        var preview = Math.Min(frame.Coils.Length, 16);
        for (var i = 0; i < preview; i++)
        {
            sb.Append(frame.Coils[i] ? '1' : '0');
        }

        if (frame.Coils.Length > preview)
        {
            sb.Append(CultureInfo.InvariantCulture, $"… ({frame.Coils.Length})");
        }

        sb.Append(']');
        return sb.ToString();
    }
}
