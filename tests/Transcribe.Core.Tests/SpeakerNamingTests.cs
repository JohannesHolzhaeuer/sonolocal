using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SpeakerNamingTests
{
    [Fact]
    public void OptionsWithoutPoolOrSavedIsEmpty()
    {
        Assert.Empty(SpeakerNaming.Options(null, null));
    }

    [Fact]
    public void OptionsTakeThePoolInOrder()
    {
        Assert.Equal(
            ["Dr. Weber", "Anna"],
            SpeakerNaming.Options(["Dr. Weber", "Anna"], null));
    }

    [Fact]
    public void OptionsAddTheSavedNamesThatAreNotInThePool()
    {
        var saved = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SPEAKER_00"] = "Mutter",
            ["SPEAKER_01"] = "Dr. Weber", // already in the pool
        };
        Assert.Equal(
            ["Dr. Weber", "Anna", "Mutter"],
            SpeakerNaming.Options(["Dr. Weber", "Anna"], saved));
    }

    [Fact]
    public void OptionsDropNullEntries()
    {
        var pool = new List<string> { "a", null! };
        var saved = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SPEAKER_00"] = null!,
        };
        Assert.Equal(["a"], SpeakerNaming.Options(pool, saved));
    }

    [Fact]
    public void OptionsCollapseCaseDifferencesTrimAndDropBlanks()
    {
        var saved = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SPEAKER_00"] = "dr. weber", // the pool entry, different case
            ["SPEAKER_01"] = "   ", // blank
        };
        Assert.Equal(
            ["Dr. Weber", "Mutter"],
            SpeakerNaming.Options(["Dr. Weber", "", "  Mutter "], saved));
    }
}
