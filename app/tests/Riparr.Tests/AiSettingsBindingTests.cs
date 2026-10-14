using Microsoft.Extensions.Configuration;
using Riparr.Core.Configuration;

namespace Riparr.Tests;

// Pins why the settings modal saves a cleared number field as "unset" (SaveNumber) rather than "":
// an empty string doesn't bind to a number and fails every options read.
public class AiSettingsBindingTests
{
    private static RiparrOptions Bind(Dictionary<string, string?> values)
    {
        var options = new RiparrOptions();
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Riparr").Bind(options);
        return options;
    }

    [Fact]
    public void Empty_string_for_a_number_breaks_binding()
    {
        Assert.Throws<InvalidOperationException>(() => Bind(new() { ["Riparr:Ai:RequestsPerMinute"] = "" }));
    }

    [Fact]
    public void Unset_numbers_bind_to_defaults_and_blank_text_stays_blank()
    {
        var options = Bind(new() { ["Riparr:Ai:SpeechModel"] = "", ["Riparr:Tracks:PreferredAudioLanguages"] = "" });

        Assert.Equal(0, options.Ai.RequestsPerMinute);
        Assert.False(options.Ai.AutoSuggest);
        Assert.Equal(0.8, options.Ai.AutoApplyConfidence);
        Assert.Equal("", options.Tracks.PreferredAudioLanguages);
    }
}
