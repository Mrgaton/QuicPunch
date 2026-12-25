#nullable enable
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

[JsonSerializable(typeof(global::QuicNet.Protocols.ChatHandler.FileOffer))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage1))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage10))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage2))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatReadFrame))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatSyncRequest))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage3))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage4))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage5))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage6))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage7))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage8))]
[JsonSerializable(typeof(global::QuicNet.Serialization.ChatHandlerMessage9))]
[JsonSerializable(typeof(object))]
internal partial class SharedJsonContext : JsonSerializerContext { }
