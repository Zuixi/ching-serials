using System.Globalization;
using System.Text;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Automation;

public static class SscomQuickCommandParser
{
    private sealed class SlotDraft
    {
        public string? Payload { get; set; }

        public string? Alias { get; set; }

        public bool? IsHex { get; set; }

        public bool? AppendCrLf { get; set; }
    }

    public static async Task<IReadOnlyList<QuickCommand>> ParseFileAsync(
        string filePath,
        string groupId,
        string groupName,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var bytes = await File.ReadAllBytesAsync(filePath, ct);
        var content = DecodeSscomText(bytes);
        return Parse(content, groupId, groupName);
    }

    public static IReadOnlyList<QuickCommand> Parse(string content, string groupId, string groupName)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var normalizedGroupId = string.IsNullOrWhiteSpace(groupId) ? QuickCommandStore.DefaultGroupId : groupId.Trim();
        var normalizedGroupName = string.IsNullOrWhiteSpace(groupName) ? QuickCommandStore.DefaultGroupName : groupName.Trim();

        var slots = new SortedDictionary<int, SlotDraft>();
        var defaultAddCrLf = false;

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#' || (line[0] == '[' && line[^1] == ']'))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..];

            if (key.Equals("AddCrLf", StringComparison.OrdinalIgnoreCase)
                || key.Equals("CRLF", StringComparison.OrdinalIgnoreCase)
                || key.Equals("SendNewLine", StringComparison.OrdinalIgnoreCase))
            {
                defaultAddCrLf = IsTruthy(value);
                continue;
            }

            if (TryParseIndexedKey(key, out var prefix, out var index))
            {
                if (!slots.TryGetValue(index, out var draft))
                {
                    draft = new SlotDraft();
                    slots[index] = draft;
                }

                switch (prefix)
                {
                    case "N":
                    case "CMD":
                    case "S":
                        ApplyPayloadValue(draft, value);
                        break;
                    case "H":
                    case "HEX":
                        draft.IsHex = IsTruthy(value);
                        break;
                    case "B":
                    case "T":
                    case "NAME":
                    case "M":
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            draft.Alias = value.Trim();
                        }

                        break;
                    case "E":
                    case "RN":
                    case "CRLF":
                        draft.AppendCrLf = IsTruthy(value);
                        break;
                }
            }
        }

        var commands = new List<QuickCommand>(slots.Count);
        var order = 0;

        foreach (var (slotIndex, draft) in slots)
        {
            if (string.IsNullOrEmpty(draft.Payload))
            {
                continue;
            }

            var isHex = draft.IsHex ?? false;
            var format = isHex ? PayloadFormat.Hex : PayloadFormat.Text;
            var addCrLf = !isHex && (draft.AppendCrLf ?? defaultAddCrLf);
            var alias = !string.IsNullOrWhiteSpace(draft.Alias)
                ? draft.Alias
                : BuildFallbackAlias(draft.Payload, slotIndex);

            commands.Add(new QuickCommand(
                Id: Guid.NewGuid().ToString("N"),
                Name: alias,
                Payload: draft.Payload,
                Format: format,
                Encoding: TextEncodingKind.Utf8,
                LineEnding: addCrLf ? LineEndingKind.CrLf : LineEndingKind.None,
                ChecksumProviderId: null,
                GroupName: normalizedGroupName,
                Order: order++,
                ShortcutSlot: null,
                GroupId: normalizedGroupId,
                DelayAfterMs: null));
        }

        return commands;
    }

    private static string DecodeSscomText(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetString(bytes);
        }
    }

    private static void ApplyPayloadValue(SlotDraft draft, string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        // SSCOM 5.x format often stores "H,AA 55" / "A,AT+RST" / "1,AA 55" / "0,AT+RST"
        // or "1,AA 55,Alias" (with comma-separated flag/payload/optional alias).
        if (rawValue.Length >= 2 && rawValue[1] == ',')
        {
            var modeChar = char.ToUpperInvariant(rawValue[0]);
            if (modeChar is 'H' or 'A' or '0' or '1')
            {
                draft.IsHex ??= modeChar is 'H' or '1';
                var remainder = rawValue[2..];
                draft.Payload = remainder.Trim();
                return;
            }
        }

        draft.Payload = rawValue.Trim();
    }

    private static bool TryParseIndexedKey(string key, out string prefix, out int index)
    {
        prefix = string.Empty;
        index = 0;

        var digitStart = 0;
        while (digitStart < key.Length && char.IsLetter(key[digitStart]))
        {
            digitStart++;
        }

        if (digitStart == 0 || digitStart >= key.Length)
        {
            return false;
        }

        var numPart = key[digitStart..];
        if (!int.TryParse(numPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out index) || index < 0)
        {
            return false;
        }

        prefix = key[..digitStart].ToUpperInvariant();
        return true;
    }

    private static bool IsTruthy(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Equals("1", StringComparison.Ordinal)
            || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("H", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildFallbackAlias(string payload, int slotIndex)
    {
        var singleLine = payload.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (singleLine.Length == 0)
        {
            return $"CMD {slotIndex}";
        }

        return singleLine.Length <= 24 ? singleLine : $"{singleLine[..24]}...";
    }
}
