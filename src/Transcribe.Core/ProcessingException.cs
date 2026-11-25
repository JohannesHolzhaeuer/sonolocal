namespace Transcribe.Core;

/// <summary>A model step (transcription or summarization) failed.</summary>
public sealed class ProcessingException : Exception
{
    public ProcessingException(string message, string hint = "")
        : base(message)
    {
        Hint = hint;
    }

    /// <summary>Optional actionable hint shown under the error.</summary>
    public string Hint { get; }
}
