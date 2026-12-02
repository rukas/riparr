namespace Riparr.Core.Identify;

/// <summary>
/// Narrows a provider's <c>GET /models</c> list to models that could name titles. The OpenAI-compatible
/// list carries ids only (no capabilities), and providers list everything a key can reach - speech,
/// embeddings, image/video generation, realtime audio - so this goes by the id.
/// </summary>
public static class AiModelList
{
    private static readonly string[] NotForNaming =
    [
        "embed", "tts", "transcribe", "whisper", "audio", "live", "realtime", "image", "dall-e", "veo", "sora",
        "banana", "robotics", "computer-use", "customtools", "moderation", "aqa", "search", "babbage", "davinci",
        "lyria", "antigravity",
    ];

    /// <summary>Usable ids without Gemini's <c>models/</c> prefix, newest-looking first, with
    /// <paramref name="recommended"/> at the top when the provider lists it.</summary>
    public static IReadOnlyList<string> ForNaming(IEnumerable<string> ids, string? recommended)
    {
        var list = ids
            .Select(id => id.StartsWith("models/", StringComparison.Ordinal) ? id["models/".Length..] : id)
            .Where(id => id.Length > 0 && !NotForNaming.Any(x => id.Contains(x, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .ToList();
        if (recommended is not null && list.Remove(recommended)) list.Insert(0, recommended);
        return list;
    }
}
