using Riparr.Core.Parsing;

namespace Riparr.Tests;

public class DiscScanFailureTests
{
    // What the parser kept from a real scan of a disc with an AACS version MakeMKV 1.18 had no keys for.
    private static readonly string[] AacsErrors =
    [
        "3310 - This disc uses newer version of AACS protection. Please let us know about it by visiting http://www.makemkv.com/a/?Wx6qsFnfD+RjONHWeT0zLsAHQDR6tHQLkKUTX6t0M9tQSTTBWjD9ZttUu8Ra4A==",
        @"3332 - Saved AACS dump file as file://C:\\Users\\someone\\.MakeMKV/MKB_v82_Special_Features_35CA.tgz",
        "3303 - The volume key is unknown for this disc - video can't be decrypted",
    ];

    [Fact]
    public void Aacs_messages_explain_the_missing_keys_instead_of_a_missing_disc()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages(AacsErrors);

        Assert.Equal(DiscScanFailureKind.AacsKeyUnknown, failure.Kind);
        Assert.Contains("can't decrypt", failure.Message);
        Assert.Contains("MKB v82", failure.Message);
        Assert.DoesNotContain("tray", failure.Message);
        Assert.False(failure.RetryHelps);
    }

    [Fact]
    public void Aacs_failure_keeps_the_report_link_and_raw_messages_out_of_the_message()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages(AacsErrors);

        Assert.Equal(
            "http://www.makemkv.com/a/?Wx6qsFnfD+RjONHWeT0zLsAHQDR6tHQLkKUTX6t0M9tQSTTBWjD9ZttUu8Ra4A==",
            failure.ReportUrl);
        Assert.Equal(AacsErrors, failure.Details);
        Assert.DoesNotContain("makemkv.com", failure.Message);
        Assert.DoesNotContain("Users", failure.Message);
    }

    [Fact]
    public void Volume_key_message_alone_is_enough()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages(
            ["3303 - The volume key is unknown for this disc - video can't be decrypted"]);

        Assert.Equal(DiscScanFailureKind.AacsKeyUnknown, failure.Kind);
        Assert.Contains("newer copy protection (AACS)", failure.Message);
        Assert.DoesNotContain("MKB", failure.Message);
        Assert.Null(failure.ReportUrl);
    }

    [Fact]
    public void Other_messages_keep_the_no_titles_advice_with_details_alongside()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages(["2024 - Hardware error reading disc"]);

        Assert.Equal(DiscScanFailureKind.NoTitles, failure.Kind);
        Assert.StartsWith("No titles were found on the disc.", failure.Message);
        Assert.DoesNotContain("Hardware error", failure.Message);
        Assert.Equal(["2024 - Hardware error reading disc"], failure.Details);
        Assert.True(failure.RetryHelps);
    }

    [Fact]
    public void No_messages_at_all_is_the_plain_no_titles_failure()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages([]);

        Assert.Equal(DiscScanFailureKind.NoTitles, failure.Kind);
        Assert.Empty(failure.Details);
        Assert.Null(failure.ReportUrl);
    }

    [Fact]
    public void Exception_message_is_the_friendly_message()
    {
        var failure = DiscScanFailure.FromMakeMkvMessages(AacsErrors);
        var ex = new DiscScanException(failure);

        Assert.Equal(failure.Message, ex.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }
}
