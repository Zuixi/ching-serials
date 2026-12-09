using System.Globalization;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Converts raw 16-bit Modbus register arrays into typed display values (including 32-bit integers
/// and IEEE-754 floats across all 4 industrial byte/word orders) and parses user write input back
/// into wire registers or coils.
/// </summary>
public static class ModbusRegisterCodec
{
    private static readonly char[] _valueSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    public static bool Is32BitFormat(ModbusDataFormat format) =>
        format is ModbusDataFormat.UInt32 or ModbusDataFormat.Int32 or ModbusDataFormat.Float32;

    public static int RegisterStep(ModbusDataFormat format) => Is32BitFormat(format) ? 2 : 1;

    public static uint Combine32(ushort reg0, ushort reg1, ModbusByteOrder order)
    {
        var a = (byte)(reg0 >> 8);
        var b = (byte)(reg0 & 0xFF);
        var c = (byte)(reg1 >> 8);
        var d = (byte)(reg1 & 0xFF);

        return order switch
        {
            ModbusByteOrder.Abcd => ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d,
            ModbusByteOrder.Cdab => ((uint)c << 24) | ((uint)d << 16) | ((uint)a << 8) | b,
            ModbusByteOrder.Badc => ((uint)b << 24) | ((uint)a << 16) | ((uint)d << 8) | c,
            ModbusByteOrder.Dcba => ((uint)d << 24) | ((uint)c << 16) | ((uint)b << 8) | a,
            _ => ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d,
        };
    }

    public static (ushort Reg0, ushort Reg1) Split32(uint value, ModbusByteOrder order)
    {
        var b3 = (byte)(value >> 24);
        var b2 = (byte)(value >> 16);
        var b1 = (byte)(value >> 8);
        var b0 = (byte)(value & 0xFF);

        return order switch
        {
            ModbusByteOrder.Abcd => ((ushort)((b3 << 8) | b2), (ushort)((b1 << 8) | b0)),
            ModbusByteOrder.Cdab => ((ushort)((b1 << 8) | b0), (ushort)((b3 << 8) | b2)),
            ModbusByteOrder.Badc => ((ushort)((b2 << 8) | b3), (ushort)((b0 << 8) | b1)),
            ModbusByteOrder.Dcba => ((ushort)((b0 << 8) | b1), (ushort)((b2 << 8) | b3)),
            _ => ((ushort)((b3 << 8) | b2), (ushort)((b1 << 8) | b0)),
        };
    }

    public static string FormatValue(
        ReadOnlySpan<ushort> registers,
        int index,
        ModbusDataFormat format,
        ModbusByteOrder order)
    {
        if (index < 0 || index >= registers.Length)
        {
            return "—";
        }

        if (Is32BitFormat(format))
        {
            if (index + 1 >= registers.Length)
            {
                return "—";
            }

            var bits = Combine32(registers[index], registers[index + 1], order);
            return format switch
            {
                ModbusDataFormat.UInt32 => bits.ToString(CultureInfo.InvariantCulture),
                ModbusDataFormat.Int32 => unchecked((int)bits).ToString(CultureInfo.InvariantCulture),
                ModbusDataFormat.Float32 => BitConverter.UInt32BitsToSingle(bits).ToString("R", CultureInfo.InvariantCulture),
                _ => bits.ToString(CultureInfo.InvariantCulture),
            };
        }

        var raw = registers[index];
        return format switch
        {
            ModbusDataFormat.UInt16 => raw.ToString(CultureInfo.InvariantCulture),
            ModbusDataFormat.Int16 => unchecked((short)raw).ToString(CultureInfo.InvariantCulture),
            ModbusDataFormat.Hex16 => string.Create(CultureInfo.InvariantCulture, $"0x{raw:X4}"),
            ModbusDataFormat.Binary16 => Convert.ToString(raw, 2).PadLeft(16, '0'),
            _ => raw.ToString(CultureInfo.InvariantCulture),
        };
    }

    public static bool TryParseAddress(string? text, out ushort address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ushort.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
        }

        return ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out address);
    }

    public static bool TryParseSingleRegister(string? text, ModbusDataFormat format, out ushort value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ushort.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        if (format == ModbusDataFormat.Hex16)
        {
            return ushort.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        if (format == ModbusDataFormat.Binary16)
        {
            var clean = trimmed.Replace("_", string.Empty, StringComparison.Ordinal);
            if (clean.Length is < 1 or > 16)
            {
                return false;
            }

            try
            {
                value = Convert.ToUInt16(clean, 2);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        if (format == ModbusDataFormat.Int16 && short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
        {
            value = unchecked((ushort)s);
            return true;
        }

        if (ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        if (short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fallbackSigned))
        {
            value = unchecked((ushort)fallbackSigned);
            return true;
        }

        return false;
    }

    public static bool TryParseRegisters(
        string? text,
        ModbusDataFormat format,
        ModbusByteOrder order,
        out ushort[] registers)
    {
        registers = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var tokens = text.Split(_valueSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        var list = new List<ushort>(tokens.Length * RegisterStep(format));
        foreach (var token in tokens)
        {
            if (Is32BitFormat(format))
            {
                if (!TryParse32BitToken(token, format, out var bits))
                {
                    return false;
                }

                var (r0, r1) = Split32(bits, order);
                list.Add(r0);
                list.Add(r1);
            }
            else
            {
                if (!TryParseSingleRegister(token, format, out var reg))
                {
                    return false;
                }

                list.Add(reg);
            }
        }

        if (list.Count is < 1 or > ModbusRtuCodec.MaxWriteRegisters)
        {
            return false;
        }

        registers = [.. list];
        return true;
    }

    public static bool TryParseCoils(string? text, out bool[] coils)
    {
        coils = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var tokens = text.Split(_valueSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length is < 1 or > ModbusRtuCodec.MaxWriteCoils)
        {
            return false;
        }

        var result = new bool[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!TryParseSingleCoil(tokens[i], out result[i]))
            {
                return false;
            }
        }

        coils = result;
        return true;
    }

    public static bool TryParseSingleCoil(string? text, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        switch (text.Trim().ToUpperInvariant())
        {
            case "1" or "TRUE" or "ON" or "FF00" or "0XFF00":
                value = true;
                return true;
            case "0" or "FALSE" or "OFF" or "0000" or "0X0000":
                value = false;
                return true;
            default:
                return false;
        }
    }

    private static bool TryParse32BitToken(string token, ModbusDataFormat format, out uint bits)
    {
        bits = 0;
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(token[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bits);
        }

        switch (format)
        {
            case ModbusDataFormat.UInt32:
                return uint.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out bits);
            case ModbusDataFormat.Int32:
                if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i32))
                {
                    bits = unchecked((uint)i32);
                    return true;
                }

                return false;
            case ModbusDataFormat.Float32:
                if (float.TryParse(token, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var f32)
                    && float.IsFinite(f32))
                {
                    bits = BitConverter.SingleToUInt32Bits(f32);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }
}
