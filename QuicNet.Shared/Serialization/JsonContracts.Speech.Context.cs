#nullable enable
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

[JsonSerializable(typeof(global::QuicNet.Speech.SpeechStatus))]
internal partial class SharedJsonContext : JsonSerializerContext { }
