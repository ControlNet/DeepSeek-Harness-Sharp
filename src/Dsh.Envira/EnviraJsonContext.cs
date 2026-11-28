using System.Text.Json.Serialization;

namespace Dsh.Envira;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EnviraItemStatus))]
[JsonSerializable(typeof(IReadOnlyList<EnviraItemStatus>))]
[JsonSerializable(typeof(EnviraPlan))]
[JsonSerializable(typeof(EnviraDoctor))]
[JsonSerializable(typeof(EnviraCatalog))]
[JsonSerializable(typeof(EnviraExplain))]
[JsonSerializable(typeof(EnviraRunEvent))]
[JsonSerializable(typeof(EnviraSnapshot))]
public partial class EnviraJsonContext : JsonSerializerContext;
