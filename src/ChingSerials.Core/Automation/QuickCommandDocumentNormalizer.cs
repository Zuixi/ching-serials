using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ChingSerials.Core.Automation;

internal static class QuickCommandDocumentNormalizer
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static QuickCommandGroup CreateDefaultGroup() =>
        new(
            QuickCommandStore.DefaultGroupId,
            QuickCommandStore.DefaultGroupName,
            Order: 0,
            DefaultDelayMs: QuickCommandStore.DefaultGroupDelayMs);

    public static QuickCommandsDocument DeserializeNode(JsonNode? node)
    {
        if (node is null)
        {
            return new QuickCommandsDocument(
                QuickCommandStore.CurrentDocumentSchemaVersion,
                [CreateDefaultGroup()],
                []);
        }

        if (node is JsonArray arrayNode)
        {
            var legacyCommands = arrayNode.Deserialize<List<QuickCommand>>(_jsonOptions) ?? [];
            return MigrateFromV1(legacyCommands);
        }

        if (node is JsonObject objNode)
        {
            var doc = objNode.Deserialize<QuickCommandsDocument>(_jsonOptions);
            if (doc is not null)
            {
                return new QuickCommandsDocument(
                    QuickCommandStore.CurrentDocumentSchemaVersion,
                    doc.Groups ?? [],
                    doc.Commands ?? []);
            }
        }

        return new QuickCommandsDocument(
            QuickCommandStore.CurrentDocumentSchemaVersion,
            [CreateDefaultGroup()],
            []);
    }

    public static QuickCommandsDocument MigrateFromV1(List<QuickCommand> legacyCommands)
    {
        var groups = new List<QuickCommandGroup> { CreateDefaultGroup() };
        var byName = new Dictionary<string, QuickCommandGroup>(StringComparer.OrdinalIgnoreCase)
        {
            [QuickCommandStore.DefaultGroupName] = groups[0],
        };

        var migrated = new List<QuickCommand>(legacyCommands.Count);
        foreach (var raw in legacyCommands)
        {
            if (raw is null)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(raw.GroupName)
                ? QuickCommandStore.DefaultGroupName
                : raw.GroupName.Trim();

            if (!byName.TryGetValue(name, out var group))
            {
                var id = name.Equals(QuickCommandStore.DefaultGroupName, StringComparison.OrdinalIgnoreCase)
                    ? QuickCommandStore.DefaultGroupId
                    : Guid.NewGuid().ToString("N");
                group = new QuickCommandGroup(id, name, groups.Count, QuickCommandStore.DefaultGroupDelayMs);
                groups.Add(group);
                byName[name] = group;
            }

            migrated.Add(raw with
            {
                GroupId = group.Id,
                GroupName = group.Name,
            });
        }

        return new QuickCommandsDocument(QuickCommandStore.CurrentDocumentSchemaVersion, groups, migrated);
    }

    public static QuickCommandGroup ResolveOrCreateGroup(
        List<QuickCommandGroup> groups,
        string? groupId,
        string? groupName)
    {
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            var trimmedId = groupId.Trim();
            for (var i = 0; i < groups.Count; i++)
            {
                if (groups[i].Id.Equals(trimmedId, StringComparison.OrdinalIgnoreCase))
                {
                    return groups[i];
                }
            }
        }

        var trimmedName = string.IsNullOrWhiteSpace(groupName)
            ? QuickCommandStore.DefaultGroupName
            : groupName.Trim();

        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase))
            {
                return groups[i];
            }
        }

        if (trimmedName.Equals(QuickCommandStore.DefaultGroupName, StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < groups.Count; i++)
            {
                if (groups[i].Id.Equals(QuickCommandStore.DefaultGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    return groups[i];
                }
            }
        }

        var newId = !string.IsNullOrWhiteSpace(groupId)
            ? groupId.Trim()
            : trimmedName.Equals(QuickCommandStore.DefaultGroupName, StringComparison.OrdinalIgnoreCase)
                ? QuickCommandStore.DefaultGroupId
                : Guid.NewGuid().ToString("N");

        var created = new QuickCommandGroup(newId, trimmedName, groups.Count, QuickCommandStore.DefaultGroupDelayMs);
        groups.Add(created);
        return created;
    }

    public static (QuickCommandGroup[] Groups, QuickCommand[] Commands) Normalize(
        IEnumerable<QuickCommandGroup> rawGroups,
        IEnumerable<QuickCommand> rawCommands)
    {
        var groups = new List<QuickCommandGroup>();
        var seenGroupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawGroup in rawGroups.OrderBy(static g => g?.Order ?? int.MaxValue))
        {
            if (rawGroup is null)
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(rawGroup.Id) ? Guid.NewGuid().ToString("N") : rawGroup.Id.Trim();
            if (!seenGroupIds.Add(id))
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(rawGroup.Name)
                ? QuickCommandStore.DefaultGroupName
                : rawGroup.Name.Trim();
            var delay = Math.Clamp(rawGroup.DefaultDelayMs, QuickCommandStore.MinDelayMs, QuickCommandStore.MaxDelayMs);
            groups.Add(new QuickCommandGroup(id, name, groups.Count, delay));
        }

        if (groups.Count == 0)
        {
            groups.Add(CreateDefaultGroup());
        }

        var commands = new List<QuickCommand>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedSlots = new HashSet<int>();

        foreach (var raw in rawCommands)
        {
            if (raw is null)
            {
                continue;
            }

            var group = ResolveOrCreateGroup(groups, raw.GroupId, raw.GroupName);
            var normalized = NormalizeCommand(raw, group);
            if (!seenIds.Add(normalized.Id))
            {
                continue;
            }

            if (normalized.ShortcutSlot is int slot && !usedSlots.Add(slot))
            {
                normalized = normalized with { ShortcutSlot = null };
            }

            commands.Add(normalized);
        }

        var finalGroups = new QuickCommandGroup[groups.Count];
        for (var i = 0; i < groups.Count; i++)
        {
            finalGroups[i] = groups[i] with { Order = i };
        }

        commands.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        var finalCommands = new QuickCommand[commands.Count];
        for (var i = 0; i < commands.Count; i++)
        {
            finalCommands[i] = commands[i] with { Order = i };
        }

        return (finalGroups, finalCommands);
    }

    public static QuickCommand NormalizeCommand(QuickCommand command, QuickCommandGroup group)
    {
        var id = string.IsNullOrWhiteSpace(command.Id) ? Guid.NewGuid().ToString("N") : command.Id.Trim();
        var name = string.IsNullOrWhiteSpace(command.Name) ? id : command.Name.Trim();
        var payload = command.Payload ?? string.Empty;
        var checksumId = string.IsNullOrWhiteSpace(command.ChecksumProviderId)
            ? null
            : command.ChecksumProviderId.Trim();
        int? slot = command.ShortcutSlot is >= 1 and <= 9 ? command.ShortcutSlot : null;
        int? delayAfterMs = command.DelayAfterMs is int delay
            ? Math.Clamp(delay, QuickCommandStore.MinDelayMs, QuickCommandStore.MaxDelayMs)
            : null;

        return command with
        {
            Id = id,
            Name = name,
            Payload = payload,
            ChecksumProviderId = checksumId,
            GroupId = group.Id,
            GroupName = group.Name,
            ShortcutSlot = slot,
            DelayAfterMs = delayAfterMs,
        };
    }
}
