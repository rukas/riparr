using Riparr.Core.Identify;

namespace Riparr.Tests;

public class AiModelListTests
{
    // A slice of what Gemini's OpenAI-compatible /models returned for a real key.
    private static readonly string[] Gemini =
    [
        "models/gemini-2.5-flash", "models/gemini-2.5-pro", "models/gemini-2.5-flash-preview-tts",
        "models/gemini-flash-latest", "models/gemini-2.5-flash-image", "models/gemini-3.1-pro-preview",
        "models/gemini-3.1-pro-preview-customtools", "models/gemini-3-pro-image", "models/gemini-nano-banana-2.1",
        "models/gemini-3.5-flash", "models/gemini-3.5-transcribe", "models/gemini-3.8-flash", "models/gemini-3.8-flash-tts",
        "models/gemini-robotics-er-2-preview", "models/gemini-2.5-computer-use-preview-10-2025", "models/gemini-embedding-001",
        "models/gemini-2.5-flash-native-audio-latest", "models/gemini-3.8-live", "models/gemma-4-26b-it",
        "models/lyria-3.5", "models/antigravity-preview-latest",
    ];

    [Fact]
    public void Keeps_only_models_that_can_name_titles_with_the_recommended_one_first()
    {
        var models = AiModelList.ForNaming(Gemini, "gemini-3.8-flash");

        Assert.Equal(
            ["gemini-3.8-flash", "gemma-4-26b-it", "gemini-flash-latest", "gemini-3.5-flash", "gemini-3.1-pro-preview",
             "gemini-2.5-pro", "gemini-2.5-flash"],
            models);
    }

    [Fact]
    public void A_recommended_model_the_provider_does_not_list_is_not_added()
    {
        var models = AiModelList.ForNaming(["llama3.2-vision:11b", "qwen2.5vl:7b", "nomic-embed-text"], "gemini-3.8-flash");

        Assert.Equal(["qwen2.5vl:7b", "llama3.2-vision:11b"], models);
    }
}
