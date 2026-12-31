#nullable enable
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

/// <param name="name">Lo que dice llamarse.</param>
/// <param name="contact">Es un contacto guardado; entonces el nombre es el que le has puesto tú.</param>
internal sealed record PoolMemberInfo(string name, string certHash, bool contact);
/// <param name="networkActive">La red del pool está en marcha. Sin ella el pool espera.</param>
internal sealed record PoolInfo(string id, string name, string network, bool paused, bool networkActive, int connectedRelays, PoolMemberInfo[] members);
internal sealed record PoolsState(bool success, string? fault, int limitPerNetwork, PoolInfo[] pools);
/// <param name="invitation">Contiene el secreto del pool. Solo se envía cuando se pide.</param>
internal sealed record PoolInvitationInfo(bool success, string id, string name, string network, string invitation);
internal sealed record PoolPreview(bool success, string name, string network, bool member);

[JsonSerializable(typeof(PoolsState))]
[JsonSerializable(typeof(PoolInvitationInfo))]
[JsonSerializable(typeof(PoolPreview))]
internal partial class SharedJsonContext : JsonSerializerContext { }
