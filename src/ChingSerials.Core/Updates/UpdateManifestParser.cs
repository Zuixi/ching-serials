using System.Text;
using System.Text.Json;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Strict parser for static <c>updates/latest.json</c> manifests (<c>schemaVersion == 1</c>).
/// Validates URLs, SHA-256 hashes, safe filenames, and bounded sizes at parse time.
/// </summary>
public static class UpdateManifestParser
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxReleaseNotesUtf8Bytes = 16 * 1024;

    public static bool TryParse(
        ReadOnlySpan<byte> utf8Json,
        long maxArtifactBytes,
        out UpdateManifest? manifest,
        out string? errorDetail)
    {
        manifest = null;
        errorDetail = null;

        if (utf8Json.IsEmpty)
        {
            errorDetail = "Manifest payload is empty.";
            return false;
        }

        // Tolerate optional UTF-8 BOM.
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json[3..];
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorDetail = "Manifest root must be a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("schemaVersion", out var schemaElem)
                || schemaElem.ValueKind != JsonValueKind.Number
                || !schemaElem.TryGetInt32(out var schemaVersion)
                || schemaVersion != SupportedSchemaVersion)
            {
                errorDetail = "Unsupported or missing manifest schemaVersion.";
                return false;
            }

            if (!TryReadRequiredDateTimeOffset(root, "generatedAtUtc", out var generatedAtUtc))
            {
                errorDetail = "Missing or invalid generatedAtUtc.";
                return false;
            }

            if (!TryParseReleaseSlot(root, "stable", isPreReleaseSlot: false, maxArtifactBytes, out var stable, out errorDetail))
            {
                return false;
            }

            if (!TryParseReleaseSlot(root, "prerelease", isPreReleaseSlot: true, maxArtifactBytes, out var preRelease, out errorDetail))
            {
                return false;
            }

            manifest = new UpdateManifest(schemaVersion, generatedAtUtc, stable, preRelease);
            return true;
        }
        catch (JsonException ex)
        {
            errorDetail = $"Invalid manifest JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryParseReleaseSlot(
        JsonElement root,
        string propertyName,
        bool isPreReleaseSlot,
        long maxArtifactBytes,
        out UpdateReleaseInfo? release,
        out string? errorDetail)
    {
        release = null;
        errorDetail = null;

        if (!root.TryGetProperty(propertyName, out var slot) || slot.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (slot.ValueKind != JsonValueKind.Object)
        {
            errorDetail = $"Manifest '{propertyName}' slot must be an object or null.";
            return false;
        }

        if (!TryReadRequiredString(slot, "version", out var rawVersion)
            || !SemanticVersion.TryParse(rawVersion, out var parsedVersion))
        {
            errorDetail = $"Manifest '{propertyName}.version' is missing or not a valid SemVer 2.0 string.";
            return false;
        }

        if (!TryReadRequiredString(slot, "tag", out var tag) || tag.Length > 128)
        {
            errorDetail = $"Manifest '{propertyName}.tag' is missing or invalid.";
            return false;
        }

        if (!TryReadRequiredDateTimeOffset(slot, "publishedAtUtc", out var publishedAtUtc))
        {
            errorDetail = $"Manifest '{propertyName}.publishedAtUtc' is missing or invalid.";
            return false;
        }

        if (!TryReadRequiredString(slot, "releaseUrl", out var rawReleaseUrl)
            || !Uri.TryCreate(rawReleaseUrl, UriKind.Absolute, out var releasePageUri)
            || !UpdateHostPolicy.IsAllowedReleasePageUri(releasePageUri))
        {
            errorDetail = $"Manifest '{propertyName}.releaseUrl' is missing or points to an untrusted URL.";
            return false;
        }

        var notes = string.Empty;
        if (slot.TryGetProperty("notes", out var notesElem) && notesElem.ValueKind == JsonValueKind.String)
        {
            notes = ClampNotes(notesElem.GetString() ?? string.Empty);
        }

        if (!TryParseArtifact(slot, "installer", ".exe", maxArtifactBytes, out var installer, out errorDetail))
        {
            return false;
        }

        if (!TryParseArtifact(slot, "portable", ".zip", maxArtifactBytes, out var portable, out errorDetail))
        {
            return false;
        }

        release = new UpdateReleaseInfo(
            parsedVersion,
            tag,
            publishedAtUtc,
            releasePageUri,
            notes,
            isPreReleaseSlot || parsedVersion.IsPreRelease,
            installer,
            portable);
        return true;
    }

    private static bool TryParseArtifact(
        JsonElement slot,
        string propertyName,
        string requiredExtension,
        long maxArtifactBytes,
        out UpdateArtifact? artifact,
        out string? errorDetail)
    {
        artifact = null;
        errorDetail = null;

        if (!slot.TryGetProperty(propertyName, out var elem) || elem.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (elem.ValueKind != JsonValueKind.Object)
        {
            errorDetail = $"Artifact '{propertyName}' must be an object or null.";
            return false;
        }

        if (!TryReadRequiredString(elem, "fileName", out var fileName)
            || !UpdateHostPolicy.IsSafeArtifactFileName(fileName, requiredExtension))
        {
            errorDetail = $"Artifact '{propertyName}.fileName' is invalid or unsafe.";
            return false;
        }

        if (!TryReadRequiredString(elem, "url", out var rawUrl)
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var downloadUri)
            || !UpdateHostPolicy.IsAllowedInitialArtifactUri(downloadUri))
        {
            errorDetail = $"Artifact '{propertyName}.url' is missing or not on the allow-listed release path.";
            return false;
        }

        if (!TryReadRequiredString(elem, "sha256", out var rawSha)
            || !UpdateHostPolicy.IsValidSha256Hex(rawSha))
        {
            errorDetail = $"Artifact '{propertyName}.sha256' is missing or not a 64-character hex digest.";
            return false;
        }

        if (!elem.TryGetProperty("sizeBytes", out var sizeElem)
            || sizeElem.ValueKind != JsonValueKind.Number
            || !sizeElem.TryGetInt64(out var sizeBytes)
            || sizeBytes <= 0
            || sizeBytes > maxArtifactBytes)
        {
            errorDetail = $"Artifact '{propertyName}.sizeBytes' is invalid or exceeds the allowed cap.";
            return false;
        }

        artifact = new UpdateArtifact(fileName, downloadUri, rawSha.ToLowerInvariant(), sizeBytes);
        return true;
    }

    private static bool TryReadRequiredString(JsonElement parent, string name, out string value)
    {
        value = string.Empty;
        if (!parent.TryGetProperty(name, out var elem) || elem.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = elem.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = raw.Trim();
        return true;
    }

    private static bool TryReadRequiredDateTimeOffset(JsonElement parent, string name, out DateTimeOffset value)
    {
        value = default;
        if (!parent.TryGetProperty(name, out var elem) || elem.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return elem.TryGetDateTimeOffset(out value);
    }

    private static string ClampNotes(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Trim();

        if (Encoding.UTF8.GetByteCount(normalized) <= MaxReleaseNotesUtf8Bytes)
        {
            return normalized;
        }

        // Truncate cleanly on a UTF-8 scalar value boundary, leaving room for "...".
        const string Ellipsis = "...";
        var budget = MaxReleaseNotesUtf8Bytes - Ellipsis.Length;
        var bytesUsed = 0;
        var sb = new StringBuilder();
        foreach (var rune in normalized.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytesUsed + runeBytes > budget)
            {
                break;
            }

            sb.Append(rune);
            bytesUsed += runeBytes;
        }

        sb.Append(Ellipsis);
        return sb.ToString();
    }
}
