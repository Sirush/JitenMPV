using JitenMPV.Core.Media;
using Microsoft.Extensions.Logging;

namespace JitenMPV.Core.Transcription;

public sealed class TranscriptionAudioExtractor(FfmpegRunner ffmpeg, ILogger logger)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    private sealed record Encoding(string Encoder, string Extension, string[] Args);

    /// <summary>Mono 16 kHz Opus at 32 kbps is what the server's model was benchmarked on; AAC is for ffmpeg builds without libopus.</summary>
    private static readonly Encoding[] Encodings =
    [
        new("libopus", "webm", ["-c:a", "libopus", "-b:a", "32k", "-application", "voip", "-f", "webm"]),
        new("aac", "m4a", ["-c:a", "aac", "-b:a", "48k", "-f", "mp4"])
    ];

    /// <param name="onProgress">Receives the share of the file encoded so far, from 0 to 1.</param>
    /// <returns>The encoded file, or null when ffmpeg could not produce one.</returns>
    public async Task<string?> ExtractAsync(
        TranscriptionTarget target, string outputDirectory, Action<double> onProgress, CancellationToken ct)
    {
        foreach (var encoding in Encodings)
        {
            if (!await FfmpegEncoders.IsAvailableAsync(ffmpeg, encoding.Encoder, logger, ct)) continue;

            var output = Path.Combine(outputDirectory, $"transcribe.{encoding.Extension}");
            var result = await ffmpeg.RunWithProgressAsync(
                BuildArgs(target, encoding, output), Timeout,
                seconds =>
                {
                    if (target.DurationSeconds > 0)
                        onProgress(Math.Clamp(seconds / target.DurationSeconds, 0, 1));
                }, ct);

            if (result.Succeeded && File.Exists(output)) return output;

            if (FfmpegEncoders.IsMissingEncoderError(result.Stderr, encoding.Encoder))
            {
                FfmpegEncoders.MarkMissing(encoding.Encoder, logger);
                continue;
            }

            logger.LogWarning("Extracting audio track {Track} of {Path} failed (exit {Code}): {Error}",
                target.AudioIndex, target.VideoPath, result.ExitCode, result.ErrorTail);
            return null;
        }

        logger.LogWarning("This ffmpeg build has no usable audio encoder for transcription");
        return null;
    }

    /// <summary>first_pts=0 pads an audio stream that starts late with silence, so a line's time in the transcript is its time in the file.</summary>
    private static List<string> BuildArgs(TranscriptionTarget target, Encoding encoding, string output) =>
    [
        "-i", target.VideoPath,
        "-map", $"0:a:{target.AudioIndex}",
        "-map_chapters", "-1", "-map_metadata", "-1",
        "-vn", "-sn", "-dn",
        "-af", "aresample=16000:async=1:first_pts=0",
        "-ac", "1",
        .. encoding.Args,
        output
    ];
}
