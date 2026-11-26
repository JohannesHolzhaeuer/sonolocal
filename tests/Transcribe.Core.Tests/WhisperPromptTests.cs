using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class WhisperPromptTests
{
    [Fact]
    public void Build_NothingSetIsNull()
    {
        Assert.Null(WhisperPrompt.Build(null, null));
        Assert.Null(WhisperPrompt.Build("general", null));
        Assert.Null(WhisperPrompt.Build(null, "   "));
    }

    [Fact]
    public void Build_UnknownTypeActsLikeNone()
    {
        Assert.Null(WhisperPrompt.Build("podcast", null));
        Assert.Equal("Frequently used terms: x.", WhisperPrompt.Build("podcast", "x"));
    }

    [Theory]
    [InlineData("doctor", "This is a recording of a doctor appointment. ")]
    [InlineData("meeting", "This is a recording of a team meeting. ")]
    [InlineData("interview", "This is a recording of an interview. ")]
    [InlineData("lecture", "This is a recording of a lecture or presentation. ")]
    [InlineData("phone", "This is a recording of a phone call. ")]
    public void Build_TypeOnlyYieldsThePhrase(string value, string phrase)
    {
        Assert.Equal(phrase, WhisperPrompt.Build(value, null));
    }

    [Fact]
    public void Build_DictionaryOnlyYieldsTheTermsLine()
    {
        Assert.Equal(
            "Frequently used terms: osteochondroma, pain therapy.",
            WhisperPrompt.Build(null, "osteochondroma, pain therapy"));
    }

    [Fact]
    public void Build_TypeAndDictionaryCombine()
    {
        Assert.Equal(
            "This is a recording of a team meeting. Frequently used terms: roadmap, OKR.",
            WhisperPrompt.Build("meeting", "roadmap, OKR"));
    }

    [Fact]
    public void Build_TermsSplitOnCommaAndSemicolonAndAreTrimmedDeduplicated()
    {
        Assert.Equal(
            "Frequently used terms: a, b, c.",
            WhisperPrompt.Build(null, " a , b ;  A ,,c,, "));
    }

    [Fact]
    public void Build_TermsAreCappedAtMaxTerms()
    {
        var many = string.Join(",", Enumerable.Range(0, WhisperPrompt.MaxTerms + 5).Select(i => $"t{i}"));
        var expected = "Frequently used terms: "
            + string.Join(", ", Enumerable.Range(0, WhisperPrompt.MaxTerms).Select(i => $"t{i}")) + ".";
        Assert.Equal(expected, WhisperPrompt.Build(null, many));
    }

    [Fact]
    public void Types_AreUniqueAndGeneralIsFirst()
    {
        Assert.Equal("general", WhisperPrompt.Types[0].Value);
        Assert.Null(WhisperPrompt.Types[0].Phrase);
        Assert.Equal(WhisperPrompt.Types.Count, WhisperPrompt.Types.Select(t => t.Value).Distinct().Count());
    }
}
