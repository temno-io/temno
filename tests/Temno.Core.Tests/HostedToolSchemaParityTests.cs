using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Agent;
using Temno.Mcp;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Local MCP clients read tool schemas from <see cref="McpToolRegistry"/>; the hosted agent reads the
/// Gateway's copy, <c>src/Temno.Gateway/Agent/approved-tools.json</c>, which ships only with a Gateway
/// deploy. makes that copy an export of the registry: this test fails when the two drift, and
/// regenerates the file when <c>TEMNO_UPDATE_HOSTED_TOOLS=1</c> is set. the export flag tests stay,
/// since they pin the registry text to what the exporter does.
/// </summary>
public sealed class HostedToolSchemaParityTests
{
    private const string HostedToolsRelativePath = "src/Temno.Gateway/Agent/approved-tools.json";
    private const string UpdateVariable = "TEMNO_UPDATE_HOSTED_TOOLS";

    /// <summary>
    /// The registry's implemented tools in registry order, as the OpenAI-style function list the Gateway
    /// loads. The default encoder keeps the file's existing escaping (' and friends); the file is
    /// written with LF, and compared with line endings normalized.
    /// </summary>
    public static string ExportHostedTools()
    {
        var tools = new JsonArray();
        var names = new List<string>();
        foreach (var tool in McpToolRegistry.Tools.Where(t => ToolExecutor.ImplementedTools.Contains(t.Name)))
        {
            // Each tool carries its group; the Gateway strips it, so a tool's schema bytes are unchanged.
            var group = HostedToolGroups.GroupOf(tool.Name) ?? throw new InvalidOperationException(
                $"{tool.Name} has no hosted tool group. Place it in HostedToolGroups.Map (src/Temno.Core/Agent/HostedToolGroups.cs).");
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["group"] = group,
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.InputSchema.DeepClone(),
                },
            });
            names.Add(tool.Name);
        }
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["group"] = HostedToolGroups.LoaderGroup,
            ["function"] = HostedToolGroups.LoaderFunction(names),
        });
        return tools.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n");
    }

    // What a hosted call carries before the model loads anything.
    [Fact]
    public void CoreGroupAndLoader_StaySmall()
    {
        var exported = JsonNode.Parse(ExportHostedTools())!.AsArray().Select(t => t!.AsObject()).ToList();
        long Bytes(JsonObject t)
        {
            var copy = (JsonObject)t.DeepClone();
            copy.Remove("group");
            return System.Text.Encoding.UTF8.GetByteCount(copy.ToJsonString());
        }
        var all = exported.Sum(Bytes);
        var attached = exported.Where(t => t["group"]!.GetValue<string>() is HostedToolGroups.CoreGroup or HostedToolGroups.LoaderGroup).Sum(Bytes);
        Assert.True(attached * 3 < all, $"core + loader {attached} bytes of {all}: the first call should carry under a third.");
        Assert.True(attached < 24_000, $"core + loader is {attached} bytes.");
    }

    [Fact]
    public void EveryInAppTool_IsGroupedOnce_AndTheLoaderNamesEveryInAppGroup()
    {
        var mapped = HostedToolGroups.Map.SelectMany(g => g.Tools).ToList();
        Assert.Equal(mapped.Count, mapped.Distinct(StringComparer.Ordinal).Count());
        var implemented = McpToolRegistry.Tools.Where(t => ToolExecutor.ImplementedTools.Contains(t.Name)).Select(t => t.Name).ToList();
        Assert.All(implemented, name => Assert.NotNull(HostedToolGroups.GroupOf(name)));
        var loader = HostedToolGroups.LoaderFunction(implemented);
        var enumerated = loader["parameters"]!["properties"]!["groups"]!["items"]!["enum"]!.AsArray()
            .Select(v => v!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var inApp = implemented.Where(n => !AgentToolGate.ProjectTools.Contains(n)).Select(n => HostedToolGroups.GroupOf(n)!)
            .Where(g => g != HostedToolGroups.CoreGroup).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(inApp.Order(StringComparer.Ordinal), enumerated.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("projects", enumerated);
        foreach (var name in implemented.Where(n => HostedToolGroups.GroupOf(n) is not (HostedToolGroups.CoreGroup or "projects")))
            Assert.Contains(name, loader["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void ApprovedTools_IsTheRegistryExport()
    {
        var expected = ExportHostedTools();
        var path = FindRepoFile(HostedToolsRelativePath);
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(path, expected);
            return;
        }

        Assert.True(
            expected == File.ReadAllText(path).ReplaceLineEndings("\n"),
            $"{HostedToolsRelativePath} differs from the registry. Run this test once with {UpdateVariable}=1 to regenerate it.");
    }

    [Fact]
    public void ApprovedTools_OfferTheQuoteTools()
    {
        var names = JsonNode.Parse(ExportHostedTools())!.AsArray()
            .Select(t => t!["function"]!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("quote_image", names);
        Assert.Contains("edit_image", names);
        Assert.Contains("quote_media", names);
    }

    [Fact]
    public void EveryArraySchema_DeclaresItsItems()
    {
        var missing = new List<string>();
        foreach (var tool in McpToolRegistry.Tools)
            Walk(tool.InputSchema, tool.Name);
        Assert.Empty(missing);

        void Walk(JsonNode? node, string path)
        {
            if (node is not JsonObject schema) return;
            if (schema["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "array"
                && schema["items"] is not JsonObject)
                missing.Add(path);
            if (schema["properties"] is JsonObject properties)
                foreach (var (key, property) in properties)
                    Walk(property, path + "." + key);
            Walk(schema["items"], path + "[]");
            foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
                if (schema[keyword] is JsonArray branches)
                    for (var i = 0; i < branches.Count; i++)
                        Walk(branches[i], $"{path}.{keyword}[{i}]");
        }
    }

    [Theory]
    [InlineData("generate_video")]
    [InlineData("generate_image")]
    [InlineData("generate_audio")]
    [InlineData("upscale_media")]
    [InlineData("quote_media")]
    public void GenerationSchemas_DescribeNoHostedLegacyRoute(string tool)
    {
        var text = McpToolRegistry.Tools.Single(t => t.Name == tool).Description
            + McpToolRegistry.Tools.Single(t => t.Name == tool).InputSchema.ToJsonString();
        Assert.DoesNotContain("legacy model", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("legacy path", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("legacy arguments", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expanded", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("H3", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("export_project")]
    [InlineData("save_export_preset")]
    public void QualityAndDeprecatedFlags_DescribeHonestExportBehavior(string tool)
    {
        var qualityText = RegistryDescription(tool, "quality");
        Assert.Contains("x264", qualityText);
        Assert.Contains("NVENC", qualityText);
        Assert.Contains("AMF", qualityText);
        Assert.Contains("QSV", qualityText);
        Assert.Contains("proresProfile", qualityText);

        var maxQText = RegistryDescription(tool, "maxRenderQuality");
        Assert.DoesNotContain("Lanczos", maxQText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Deprecated alias for quality='maximum'", maxQText);

        var maxBitText = RegistryDescription(tool, "maxBitDepth");
        Assert.Contains("Deprecated compatibility flag", maxBitText);
        Assert.Contains("no longer switches the codec", maxBitText);
        Assert.Contains("HEVC 10-bit HDR", maxBitText);
        Assert.Contains("8-bit SDR render", maxBitText);
    }

    // Quality now changes rate control on every non-ProRes encoder (unless an explicit bitrate overrides it).
    [Theory]
    [InlineData("libx264", VideoCodec.H264, false, true)]
    [InlineData("libx265", VideoCodec.H265, false, true)]
    [InlineData("libx264", VideoCodec.H264, true, false)]
    [InlineData("libopenh264", VideoCodec.H264, false, true)]
    [InlineData("h264_nvenc", VideoCodec.H264, false, true)]
    [InlineData("hevc_nvenc", VideoCodec.H265, false, true)]
    [InlineData("h264_qsv", VideoCodec.H264, false, true)]
    [InlineData("hevc_amf", VideoCodec.H265, false, true)]
    [InlineData("h264_amf", VideoCodec.H264, false, true)]
    [InlineData("prores_ks", VideoCodec.ProRes, false, false)]
    public void ExportQuality_ChangesEveryNonProResEncoder_UnlessBitrateIsExplicit(
        string encoder, VideoCodec codec, bool explicitBitrate, bool changes)
    {
        string Args(ExportQuality q) => ExportEncodeArguments.BuildVideoPassArguments(
            encoder, 1920, 1080, 30, codec, 20, q, explicitBitrate, writeFaststart: true, "out.mov");

        Assert.Equal(changes, Args(ExportQuality.Maximum) != Args(ExportQuality.Standard));
    }

    // HEVC 10-bit HDR converts the 8-bit RGBA render via zscale.
    [Fact]
    public void HevcHdr_EncodesAConversionOfTheEightBitRender()
    {
        var args = ExportEncodeArguments.BuildVideoPassArguments(
            "libx265", 1920, 1080, 30, VideoCodec.HevcHdr, 20, ExportQuality.Standard,
            explicitBitrate: false, writeFaststart: true, "out.mov");

        Assert.Contains("-f rawvideo -pix_fmt rgba", args);
        Assert.Contains("zscale=t=arib-std-b67", args);
        Assert.Contains("-pix_fmt yuv420p10le", args);
    }

    private static string RegistryDescription(string tool, string property) =>
        McpToolRegistry.Tools.Single(t => t.Name == tool)
            .InputSchema["properties"]![property]!["description"]!.GetValue<string>();

    private static string FindRepoFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{relativePath} was not found above {AppContext.BaseDirectory}.");
    }
}
