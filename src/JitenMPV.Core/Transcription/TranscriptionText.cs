using JitenMPV.Core.Api.Models;

namespace JitenMPV.Core.Transcription;

internal static class TranscriptionText
{
    public const string TrackTitle = "Jiten transcript";

    public const string NeedsJitenPlus = "Transcription needs Jiten+";
    public const string AlreadyRunning = "Transcription already in progress";
    public const string NoFile = "No file to transcribe";
    public const string NotLocal = "Only local files can be transcribed";
    public const string NoAudio = "This file has no audio track";
    public const string FfmpegMissing = "ffmpeg is missing. Press Ctrl+J to set it up.";
    public const string ExtractionFailed = "Audio extraction failed";
    public const string Queued = "Waiting in the transcription queue";
    public const string Transcribing = "Transcribing";
    public const string TranscriptLoaded = "Transcript loaded";
    public const string TranscriptSaved = "Transcript saved. It will load when the file is opened again.";
    public const string StillWaiting = "Still transcribing. The transcript will load when the file is opened again.";
    public const string NoSpeech = "No speech found in the audio";
    public const string Unreadable = "The audio could not be read";
    public const string Failed = "Transcription failed. Try again later.";
    public const string TurnedOff = "Transcription is turned off at the moment";
    public const string ApiKeyRejected = "API key rejected. Update it in the settings.";
    public const string Unreachable = "Jiten could not be reached. Check the connection and try again.";

    public static string ExtractingAudio(double fraction) => $"Extracting audio {Percent(fraction)}%";

    public static string UploadingAudio(double fraction) => $"Uploading audio {Percent(fraction)}%";

    public static string Problem(TranscriptionTargetProblem problem) => problem switch
    {
        TranscriptionTargetProblem.NotLocal => NotLocal,
        TranscriptionTargetProblem.NoAudio => NoAudio,
        _ => NoFile
    };

    public static string Refused(TranscriptionRefusal refusal) => refusal.Code switch
    {
        TranscriptionRefusalCodes.FairUse => refusal.RetryAfterSeconds is { } seconds
            ? $"Daily transcription limit reached. Try again in {Duration(seconds)}."
            : "Daily transcription limit reached. Try again later.",
        TranscriptionRefusalCodes.MethodUnavailable => TurnedOff,
        _ => string.IsNullOrWhiteSpace(refusal.Message) ? Failed : Plain(refusal.Message)
    };

    /// <returns>Null when neither the key nor the button is available to point at.</returns>
    public static string? Hint(string key, bool buttonShown)
    {
        const string lead = "No Japanese subtitles in this file.";
        var hasKey = !string.IsNullOrWhiteSpace(key);

        if (hasKey && buttonShown) return $"{lead} Press {key} or the Transcribe button to create them.";
        if (hasKey) return $"{lead} Press {key} to create them.";
        return buttonShown ? $"{lead} Use the Transcribe button to create them." : null;
    }

    private static int Percent(double fraction) => (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);

    private static string Duration(int seconds)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(seconds / 60.0));
        if (minutes < 90) return minutes == 1 ? "1 minute" : $"{minutes} minutes";

        var hours = (int)Math.Round(minutes / 60.0);
        return hours == 1 ? "1 hour" : $"{hours} hours";
    }

    /// <summary>The status line is drawn as ASS, where braces and backslashes in a server message would be read as tags.</summary>
    private static string Plain(string message)
        => message.Replace('{', '(').Replace('}', ')').Replace('\\', '/').Trim();
}
