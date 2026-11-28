using System.Text.Json;
using System.Text.Json.Serialization;
using Mosaic.Tasks.Contracts;
namespace Mosaic.Tasks.Sqlite.Internal;
internal static class SyncJson { public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never }; }
