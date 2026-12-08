using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace Temno.Core.Agent;

/// <summary>
/// The Gateway's rules for tool-result images (catalog <c>toolResultImages</c>). A turn freezes them when its
/// model takes images (<see cref="HostedChatMetadata.ToolImages"/>), so a resubmission composes the same request.
/// </summary>
public sealed class HostedImagePolicy
{
    public string[] MediaTypes { get; set; } = [];
    public int MaxPerResult { get; set; }
    // The catalog's userImages rules carry this instead of maxPerResult.
    public int MaxPerMessage { get; set; }
    public int MaxPerRequest { get; set; }
    public int MaxBytes { get; set; }
    public int MaxSide { get; set; }
    public int MaxPixels { get; set; }
    public int BaseTokens { get; set; }
    public int PixelsPerToken { get; set; }
}

public sealed class HostedToolImage
{
    public string MediaType { get; set; } = "";
    public string Data { get; set; } = "";
}

/// <summary>
/// What the composer fits an attached image to before it joins a message. Well inside the Gateway's per-image
/// rules (1 MiB, 4,096 px a side, 4,194,304 px), so four attachments, the history and the tool results share one 4 MiB
/// request; 1,568 px is the long edge Claude reads without downscaling, and the pixel cap keeps each hold's image
/// allowance near 8,700 tokens.
/// </summary>
public static class ChatImageLimits
{
    public const int MaxPerMessage = 4;
    public const int MaxLongEdge = 1568;
    public const int MaxPixels = 1_200_000;
    public const int MaxEncodedBytes = 384 * 1024;
    public static readonly string[] MediaTypes = ["image/png", "image/jpeg"];

    private static readonly HostedImagePolicy Rules = new()
    {
        MediaTypes = MediaTypes, MaxPerMessage = MaxPerMessage, MaxBytes = MaxEncodedBytes, MaxSide = MaxLongEdge,
        MaxPixels = MaxPixels,
    };

    /// <summary>The largest size inside the long edge and the pixel cap with the same aspect, never upscaled.</summary>
    public static (int Width, int Height) Fit(int width, int height)
    {
        if (width < 1 || height < 1) return (Math.Max(1, width), Math.Max(1, height));
        double scale = Math.Min(1.0, Math.Min((double)MaxLongEdge / Math.Max(width, height),
            Math.Sqrt((double)MaxPixels / ((long)width * height))));
        int w = Math.Max(1, (int)Math.Floor(width * scale)), h = Math.Max(1, (int)Math.Floor(height * scale));
        // Floor keeps both inside the caps; the guard covers a rounding edge on the pixel cap.
        while ((long)w * h > MaxPixels) { w = Math.Max(1, w - 1); h = Math.Max(1, (int)Math.Floor((double)height * w / width)); }
        return (w, h);
    }

    /// <summary>The attachment's real size when its bytes are a PNG or JPEG inside these limits, else null.</summary>
    public static (int Width, int Height)? Validate(string? mediaType, string? base64) =>
        HostedImages.Accepted(Rules, mediaType, base64);

    /// <summary>True when <paramref name="image"/> is one the composer could have made, with its stated size.</summary>
    public static bool IsValid(AgentImageAttachment image) =>
        Validate(image.MediaType, image.Base64) is { } size && size.Width == image.Width && size.Height == image.Height;
}

/// <summary>
/// Which of a tool result's images go to the hosted agent. Every choice is a pure function of the saved
/// tool-result blocks and the frozen policy, so a lost acknowledgment resubmits byte-identical results. An image left
/// out is named in a note on the result's text, so the model knows a picture existed.
/// </summary>
public static class HostedImages
{
    // Tool results share the Gateway's 4 MiB request with their text, measured as sent (JSON escapes included), with room
    // for the Gateway's width and height and Postgres's spacing; history shares it with the conversation, the
    // instructions and the tool schemas.
    public const int RequestBytes = 3 * 1024 * 1024 + 512 * 1024;
    public const int RequestImageChars = 3 * 1024 * 1024;
    public const int HistoryImageChars = 2 * 1024 * 1024;
    public const int HistoryRequestChars = 3 * 1024 * 1024;
    public const int HistoryImages = 8;
    // The label and image-part wrapping the Gateway adds around each forwarded image, for the composer's estimate.
    private const int PartOverheadBytes = 64;

    /// <summary>The image's size when it meets the policy, or null when the Gateway would refuse it.</summary>
    public static (int Width, int Height)? Accepted(HostedImagePolicy policy, string? mediaType, string? data)
    {
        if (mediaType is null || data is not { Length: > 0 } || policy.MediaTypes is not { } types || !types.Contains(mediaType, StringComparer.Ordinal)
            || data.Length % 4 != 0 || data.Length > (policy.MaxBytes + 2L) / 3 * 4
            || data.Any(c => !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '=')))
            return null;
        var bytes = new byte[data.Length / 4 * 3];
        if (!Convert.TryFromBase64String(data, bytes, out var length) || length > policy.MaxBytes) return null;
        var size = mediaType == "image/png" ? Png(bytes.AsSpan(0, length))
            : mediaType == "image/jpeg" ? Jpeg(bytes.AsSpan(0, length)) : null;
        if (size is not { } s || s.Width < 1 || s.Height < 1 || s.Width > policy.MaxSide || s.Height > policy.MaxSide
            || (long)s.Width * s.Height > policy.MaxPixels)
            return null;
        return s;
    }

    private static (int Width, int Height)? Png(ReadOnlySpan<byte> b)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (b.Length < 24 || !b[..8].SequenceEqual(signature) || !b.Slice(12, 4).SequenceEqual("IHDR"u8)) return null;
        uint w = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(16, 4)), h = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(20, 4));
        return w > int.MaxValue || h > int.MaxValue ? null : ((int)w, (int)h);
    }

    private static (int Width, int Height)? Jpeg(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return null;
        var i = 2;
        while (i + 3 < b.Length)
        {
            if (b[i] != 0xFF) return null;
            var marker = b[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) { i += 2; continue; }
            if (marker is 0xD9 or 0xDA) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 2, 2));
            if (length < 2 || i + 2 + length > b.Length) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return length < 7 ? null
                    : (BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 7, 2)), BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 5, 2)));
            i += 2 + length;
        }
        return null;
    }

    /// <summary>The Gateway's token allowance for one image: what holds count instead of its base64.</summary>
    public static long Tokens(HostedImagePolicy policy, int width, int height) =>
        policy.BaseTokens + ((long)width * height + policy.PixelsPerToken - 1) / Math.Max(1, policy.PixelsPerToken);

    private static IEnumerable<AgentToolResultBlock> ImageBlocks(IEnumerable<AgentToolResultBlock>? content) =>
        (content ?? []).Where(c => c.Kind == AgentToolResultBlock.KindImage);

    /// <summary>"image 3 of 5", "images 4–5 of 5" or "images 2, 4 and 5 of 5": the tool's own 1-based order.</summary>
    public static string Positions(IReadOnlyList<int> positions, int total)
    {
        if (positions.Count == 1) return $"image {positions[0]} of {total}";
        var run = positions.Zip(positions.Skip(1)).All(p => p.Second == p.First + 1);
        var list = run ? $"{positions[0]}–{positions[^1]}"
            : string.Join(", ", positions.Take(positions.Count - 1)) + " and " + positions[^1];
        return $"images {list} of {total}";
    }

    private static string Note(IReadOnlyList<int> positions, int total, string state) =>
        $"\n[Temno: {Positions(positions, total)} from this tool result {(positions.Count == 1 ? "was" : "were")} not sent: {state}.]";

    private sealed class Draft(HostedToolResult result, int total)
    {
        public HostedToolResult Result { get; } = result;
        public int Total { get; } = total;
        public List<(int Position, HostedToolImage Image)> Attached { get; } = [];
        public List<int> Over { get; } = [];
        public List<int> Refused { get; } = [];

        public HostedToolResult Render()
        {
            var content = Result.Content;
            if (Over.Count > 0) content += Note([.. Over.Order()], Total, "over the hosted size limit");
            if (Refused.Count > 0) content += Note(Refused, Total, "not a PNG or JPEG the hosted service accepts");
            return new HostedToolResult
            {
                Id = Result.Id, Content = content,
                Images = Attached.Count > 0 ? [.. Attached.Select(a => a.Image)] : null,
            };
        }
    }

    /// <summary>
    /// The results to submit, in call order, with each one's images from its saved tool-result block, in the tool's
    /// order. Without a policy (a model or Gateway that takes no images) they are text only, exactly as in legacy builds.
    /// The serialized body stays within <see cref="RequestBytes"/>: the last attached images give way first.
    /// </summary>
    public static List<HostedToolResult> Compose(IReadOnlyList<HostedToolResult> results,
        Func<string, IReadOnlyList<AgentToolResultBlock>?> blocks, HostedImagePolicy? policy)
    {
        if (policy is null) return [.. results.Select(r => new HostedToolResult { Id = r.Id, Content = r.Content })];
        var drafts = new List<Draft>();
        int count = 0;
        long chars = 0;
        foreach (var result in results)
        {
            var images = ImageBlocks(blocks(result.Id)).ToList();
            var draft = new Draft(result, images.Count);
            for (var i = 0; i < images.Count; i++)
            {
                var block = images[i];
                if (Accepted(policy, block.MediaType, block.Base64) is null) { draft.Refused.Add(i + 1); continue; }
                if (draft.Attached.Count >= policy.MaxPerResult || count >= policy.MaxPerRequest
                    || chars + block.Base64!.Length > RequestImageChars) { draft.Over.Add(i + 1); continue; }
                draft.Attached.Add((i + 1, new HostedToolImage { MediaType = block.MediaType!, Data = block.Base64! }));
                count++;
                chars += block.Base64!.Length;
            }
            drafts.Add(draft);
        }
        var composed = drafts.Select(d => d.Render()).ToList();
        // Text, JSON escapes (a base64 '+' is sent as +) and notes count too: drop from the end until it fits.
        while (HostedAgentClient.ToolResultsBytes(composed) > RequestBytes && drafts.LastOrDefault(d => d.Attached.Count > 0) is { } last)
        {
            last.Over.Add(last.Attached[^1].Position);
            last.Attached.RemoveAt(last.Attached.Count - 1);
            composed = [.. drafts.Select(d => d.Render())];
        }
        return composed;
    }

    /// <summary>
    /// The history's tool messages with images: the newest first, up to <see cref="HistoryImages"/> and
    /// <see cref="HistoryImageChars"/>, and only while the whole history stays under <see cref="HistoryRequestChars"/>.
    /// An older picture is named in a note.
    /// </summary>
    public static void AttachToHistory(JsonArray messages, IReadOnlyDictionary<JsonObject, IReadOnlyList<AgentToolResultBlock>> blocks,
        HostedImagePolicy policy) =>
        AttachToHistory(messages, blocks, policy, new Dictionary<JsonObject, IReadOnlyList<AgentImageAttachment>>(), null);

    /// <summary>
    /// Tool results' images under <paramref name="toolPolicy"/> and the user's own attachments under
    /// <paramref name="userPolicy"/>, sharing one budget, newest first. The final message, when it is the user's, is the
    /// one being sent: its attachments always go (up to the policy's per-message limit), and count against the budget
    /// before anything older. Without a user policy (a model or Gateway that takes no user images) each user message
    /// keeps its text and names what it held.
    /// </summary>
    public static void AttachToHistory(JsonArray messages,
        IReadOnlyDictionary<JsonObject, IReadOnlyList<AgentToolResultBlock>> blocks, HostedImagePolicy? toolPolicy,
        IReadOnlyDictionary<JsonObject, IReadOnlyList<AgentImageAttachment>> userImages, HostedImagePolicy? userPolicy)
    {
        long room = Math.Min(HistoryImageChars, HistoryRequestChars - (long)Encoding.UTF8.GetByteCount(messages.ToJsonString()));
        int count = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject message) continue;
            if (userImages.TryGetValue(message, out var attached))
            {
                AttachUserImages(message, attached, userPolicy, sending: i == messages.Count - 1, ref count, ref room);
                continue;
            }
            if (toolPolicy is not { } policy || !blocks.TryGetValue(message, out var content)) continue;
            var all = ImageBlocks(content).ToList();
            var images = new JsonArray();
            var omitted = new List<int>();
            for (var p = 0; p < all.Count; p++)
            {
                var block = all[p];
                if (Accepted(policy, block.MediaType, block.Base64) is null) { omitted.Add(p + 1); continue; }
                var cost = block.Base64!.Length + PartOverheadBytes;
                if (images.Count >= policy.MaxPerResult || count >= Math.Min(HistoryImages, policy.MaxPerRequest) || cost > room)
                {
                    omitted.Add(p + 1);
                    continue;
                }
                images.Add(new JsonObject { ["mediaType"] = block.MediaType, ["data"] = block.Base64 });
                count++;
                room -= cost;
            }
            // Named by the tool's own order, so the attached pictures pair with the frames the text lists.
            if (omitted.Count > 0)
                message["content"] = (message["content"]?.GetValue<string>() ?? "")
                    + $"\n[Temno: {Positions(omitted, all.Count)} from this tool result {(omitted.Count == 1 ? "is" : "are")} not attached.]";
            if (images.Count > 0) message["images"] = images;
        }
    }

    private static void AttachUserImages(JsonObject message, IReadOnlyList<AgentImageAttachment> all, HostedImagePolicy? policy,
        bool sending, ref int count, ref long room)
    {
        if (all.Count == 0) return;
        if (policy is null)
        {
            AppendNote(message, $"[Temno: the user attached {all.Count} image{(all.Count == 1 ? "" : "s")} to this message; this model does not take images, so {(all.Count == 1 ? "it was" : "they were")} not sent.]");
            return;
        }
        var images = new JsonArray();
        var omitted = new List<int>();
        int perMessage = policy.MaxPerMessage > 0 ? policy.MaxPerMessage : ChatImageLimits.MaxPerMessage;
        // The catalog's userImages names no per-request cap (the Gateway's is toolResultImages', 20, above this history's
        // 8), so an absent one means the history cap alone.
        int historyCap = policy.MaxPerRequest > 0 ? Math.Min(HistoryImages, policy.MaxPerRequest) : HistoryImages;
        for (var p = 0; p < all.Count; p++)
        {
            var image = all[p];
            var cost = (image.Base64?.Length ?? 0) + PartOverheadBytes;
            if (Accepted(policy, image.MediaType, image.Base64) is null || images.Count >= perMessage
                || (!sending && (count >= historyCap || cost > room)))
            {
                omitted.Add(p + 1);
                continue;
            }
            images.Add(new JsonObject { ["mediaType"] = image.MediaType, ["data"] = image.Base64 });
            count++;
            room -= cost;
        }
        if (omitted.Count > 0)
            AppendNote(message, $"[Temno: {Positions(omitted, all.Count)} the user attached to this message {(omitted.Count == 1 ? "is" : "are")} no longer attached.]");
        if (images.Count > 0) message["images"] = images;
    }

    private static void AppendNote(JsonObject message, string note)
    {
        var text = message["content"]?.GetValue<string>() ?? "";
        message["content"] = text.Length == 0 ? note : text + "\n" + note;
    }

    /// <summary>
    /// Quote messages as the Gateway measures them: the JSON without the images, plus each image's token allowance and
    /// its part wrapping. Display only; the quote's figures win.
    /// </summary>
    public static long MeasuredBytes(JsonArray messages, HostedImagePolicy? policy)
    {
        if (policy is null || !messages.Any(m => m is JsonObject o && o.ContainsKey("images")))
            return Encoding.UTF8.GetByteCount(messages.ToJsonString());
        var copy = (JsonArray)messages.DeepClone();
        long allowance = 0;
        foreach (var message in copy.OfType<JsonObject>())
        {
            if (message["images"] is not JsonArray images) continue;
            foreach (var image in images.OfType<JsonObject>())
                if (Accepted(policy, image["mediaType"]?.GetValue<string>(), image["data"]?.GetValue<string>()) is { } size)
                    allowance += Tokens(policy, size.Width, size.Height) + PartOverheadBytes;
            message.Remove("images");
        }
        return Encoding.UTF8.GetByteCount(copy.ToJsonString()) + allowance;
    }
}
