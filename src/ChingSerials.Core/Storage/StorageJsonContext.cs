using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Updates;

namespace ChingSerials.Core.Storage;

/// <summary>
/// Compile-time System.Text.Json source-generation context for all Core storage documents,
/// eliminating reflection-based metadata construction and JIT overhead on cold startup.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<AppSettings>))]
[JsonSerializable(typeof(List<DeviceProfile>))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<List<DeviceProfile>>))]
[JsonSerializable(typeof(UpdateState))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<UpdateState>))]
[JsonSerializable(typeof(List<AutoReplyRule>))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<List<AutoReplyRule>>))]
[JsonSerializable(typeof(List<SendHistoryEntry>))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<List<SendHistoryEntry>>))]
[JsonSerializable(typeof(List<SequenceDefinition>))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<List<SequenceDefinition>>))]
[JsonSerializable(typeof(List<ForwardRule>))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<List<ForwardRule>>))]
[JsonSerializable(typeof(ModbusMasterConfig))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<ModbusMasterConfig>))]
[JsonSerializable(typeof(QuickCommandsDocument))]
[JsonSerializable(typeof(AtomicJsonStore.VersionedEnvelope<QuickCommandsDocument>))]
[JsonSerializable(typeof(JsonNode))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;
