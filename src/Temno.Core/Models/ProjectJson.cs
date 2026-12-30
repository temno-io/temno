using System.Text.Json;
using System.Text.Json.Nodes;

namespace Temno.Core.Models;

/// <summary>Reading project JSON the way the Mac's decoders do.</summary>
public static class ProjectJson
{
    private static readonly JsonDocumentOptions StoredText = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// Reads <typeparamref name="T"/> from a stored object without letting one unreadable value cost
    /// the rest. The Mac decodes each key with <c>try?</c> and a default (Models/TextStyle.swift,
    /// TextAnimation.swift), so a value of the wrong type falls back to that key's default and every
    /// other key keeps what was stored, unknown keys included. A plain typed read throws on the first
    /// bad value, and a caller that then starts from a default object drops the whole style.
    /// </summary>
    public static T ReadTolerant<T>(JsonElement element) where T : class, new()
    {
        if (element.ValueKind != JsonValueKind.Object)
            return new T();
        try
        {
            return element.Deserialize<T>(JsonOptions.ForProject) ?? new T();
        }
        catch (JsonException)
        {
            // Keep each key that reads on its own; leave out the ones that do not. Project files may carry
            // comments and trailing commas (JsonOptions.ForProject), so the stored text is parsed as leniently.
            var readable = new JsonObject();
            foreach (var property in element.EnumerateObject())
            {
                try
                {
                    var value = JsonNode.Parse(property.Value.GetRawText(), documentOptions: StoredText);
                    new JsonObject { [property.Name] = value?.DeepClone() }.Deserialize<T>(JsonOptions.ForProject);
                    readable[property.Name] = value;
                }
                catch (JsonException)
                {
                }
            }
            try
            {
                return readable.Deserialize<T>(JsonOptions.ForProject) ?? new T();
            }
            catch (JsonException)
            {
                return new T();
            }
        }
    }
}
