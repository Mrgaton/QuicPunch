#nullable enable
using System.Collections.Generic;
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

internal sealed record PermissionCapabilityInfo(string id, string name, string category, string summary, string warning, string risk, string[] effects);
/// <param name="rules">Solo lo cambiado en el perfil.</param>
/// <param name="effective">Lo que resulta, con lo que hereda.</param>
internal sealed record PermissionProfileInfo(string id, string name, bool builtIn, int contacts, Dictionary<string, string> rules, Dictionary<string, string> effective);
internal sealed record PermissionsState(bool success, bool unattended, string? fault, string file, PermissionCapabilityInfo[] catalog, PermissionProfileInfo[] profiles);
/// <param name="effect">Lo elegido.</param>
/// <param name="now">Lo que se aplica en este momento.</param>
/// <param name="inherited">Lo que quedaría sin la excepción del contacto.</param>
internal sealed record ContactPermission(string id, string effect, string now, string source, string inherited, System.DateTime? untilUtc);
internal sealed record ContactPermissions(bool success, string certHash, string profile, bool codeWaived, bool codeConfigured, ContactPermission[] items);
internal sealed record PermissionCodeRequired(bool success, string error, bool codeRequired);

[JsonSerializable(typeof(PermissionsState))]
[JsonSerializable(typeof(ContactPermissions))]
[JsonSerializable(typeof(PermissionCodeRequired))]
internal partial class SharedJsonContext : JsonSerializerContext { }
