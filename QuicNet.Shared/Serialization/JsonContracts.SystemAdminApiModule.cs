#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

/// <param name="supported">Falso si la versión del contacto no tiene administración.</param>
/// <param name="reply">La respuesta del contacto, tal como viaja.</param>
internal sealed record SystemAdminState(bool success, bool supported, JsonElement? reply);

[JsonSerializable(typeof(SystemAdminState))]
internal partial class SharedJsonContext : JsonSerializerContext { }
