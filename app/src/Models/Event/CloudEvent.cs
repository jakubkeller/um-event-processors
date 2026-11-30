using System.Text.Json.Serialization;

namespace Models.Event;

public class CloudEvent<TData>
{
    [JsonPropertyName("specversion")]
    public string SpecVersion { get; set; } = "1.0";

    [JsonPropertyName("id")]
    public string Id { get; set; } = default!;

    [JsonPropertyName("source")]
    public string Source { get; set; } = default!;

    [JsonPropertyName("type")]
    public string Type { get; set; } = default!;

    [JsonPropertyName("time")]
    public DateTimeOffset Time { get; set; }

    [JsonPropertyName("subject")]
    public string? Subject { get; set; }

    [JsonPropertyName("datacontenttype")]
    public string? DataContentType { get; set; }

    [JsonPropertyName("dataschema")]
    public string? DataSchema { get; set; }

    [JsonPropertyName("navituscontext")]
    public string? NavitusContext { get; set; }

    [JsonPropertyName("navitusdataclass")]
    public string? NavitusDataClass { get; set; }

    [JsonPropertyName("navituscorrelationid")]
    public string? NavitusCorrelationId { get; set; }

    [JsonPropertyName("navitusdialect")]
    public string? NavitusDialect { get; set; }

    [JsonPropertyName("navitusorigintime")]
    public DateTimeOffset? NavitusOriginTime { get; set; }

    [JsonPropertyName("navitusactor")]
    public string? NavitusActor { get; set; }

    [JsonPropertyName("navitusdirection")]
    public string? NavitusDirection { get; set; }

    [JsonPropertyName("data")]
    public TData Data { get; set; } = default!;
}
