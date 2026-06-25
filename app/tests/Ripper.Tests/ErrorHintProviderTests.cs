using Ripper.Core.Util;

namespace Ripper.Tests;

// Ports the Get-ErrorHint cases from Tests/Test-UnitHelpers.ps1.
public class ErrorHintProviderTests
{
    [Theory]
    [InlineData("Insufficient disk space on target drive.")]
    [InlineData("cannot access the file because it is being used by another process")]
    [InlineData("MakeMKV ripping failed for title 1. Exit code: 5")]
    public void ReturnsHintForKnownErrors(string message)
    {
        Assert.NotNull(ErrorHintProvider.GetHint(message));
    }

    [Theory]
    [InlineData("some unrelated error")]
    [InlineData("")]
    [InlineData(null)]
    public void ReturnsNullForUnknownErrors(string? message)
    {
        Assert.Null(ErrorHintProvider.GetHint(message));
    }

    [Fact]
    public void MatchesCaseInsensitively()
    {
        Assert.NotNull(ErrorHintProvider.GetHint("NOT ENOUGH SPACE"));
    }

    [Fact]
    public void HintFromExceptionMessage()
    {
        Assert.NotNull(ErrorHintProvider.GetHint(new InvalidOperationException("network unable to connect")));
    }
}
