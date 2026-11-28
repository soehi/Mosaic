using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mosaic.Server.Sync;

public static class V2Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
