using System.Text.Json;
using JitenMPV.Core.Mpv;
using Microsoft.Extensions.Logging;

namespace JitenMPV.Core.Transcription;

public enum TranscriptionTargetProblem { None, NoFile, NotLocal, NoAudio }

/// <param name="MpvPath">The path exactly as mpv reports it, for telling whether the file is still the one playing.</param>
/// <param name="AudioIndex">Position among the file's own audio streams, as ffmpeg's <c>0:a:n</c> counts them.</param>
/// <param name="MayHaveJapaneseSubtitles">True for an untagged subtitle track too, since its language is unknown.</param>
public sealed record TranscriptionTarget(
    string MpvPath,
    string VideoPath,
    int AudioIndex,
    double DurationSeconds,
    string Title,
    bool JapaneseSubtitleSelected,
    bool MayHaveJapaneseSubtitles);

public static class TranscriptionTargetProbe
{
    private const int TrackListAttempts = 20;
    private static readonly TimeSpan TrackListRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <param name="waitForTracks">mpv publishes the path before it has opened the file, so a probe
    /// made on a path change has to wait for the track list to fill.</param>
    public static async Task<(TranscriptionTarget? Target, TranscriptionTargetProblem Problem)> ReadAsync(
        MpvIpcClient ipc, ILogger logger, bool waitForTracks, CancellationToken ct)
    {
        try
        {
            var mpvPath = await ipc.GetPropertyAsync<string>("path", ct);
            if (string.IsNullOrEmpty(mpvPath)) return (null, TranscriptionTargetProblem.NoFile);

            if (Uri.TryCreate(mpvPath, UriKind.Absolute, out var uri) && !uri.IsFile)
                return (null, TranscriptionTargetProblem.NotLocal);

            var videoPath = mpvPath;
            if (!Path.IsPathRooted(videoPath))
            {
                var workDir = await ipc.GetPropertyAsync<string>("working-directory", ct);
                if (!string.IsNullOrEmpty(workDir))
                    videoPath = Path.Combine(workDir, videoPath);
            }

            if (!File.Exists(videoPath)) return (null, TranscriptionTargetProblem.NotLocal);

            var tracks = await ReadTracksAsync(ipc, waitForTracks, ct);
            if (PickAudioIndex(tracks) is not { } audioIndex)
                return (null, TranscriptionTargetProblem.NoAudio);

            var duration = await ipc.GetPropertyAsync<double?>("duration", ct) ?? 0;
            var (japaneseSelected, mayHaveJapanese) = ReadSubtitleLanguages(tracks);

            return (new TranscriptionTarget(
                mpvPath, videoPath, audioIndex, Math.Max(0, duration),
                Path.GetFileNameWithoutExtension(videoPath), japaneseSelected, mayHaveJapanese),
                TranscriptionTargetProblem.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the file to transcribe from mpv");
            return (null, TranscriptionTargetProblem.NoFile);
        }
    }

    public static async Task<bool> IsStillPlayingAsync(
        MpvIpcClient ipc, TranscriptionTarget target, CancellationToken ct)
        => await ipc.GetPropertyAsync<string>("path", ct) == target.MpvPath;

    /// <returns>mpv's id of the subtitle track loaded from one of the given files, or null.</returns>
    public static async Task<int?> FindExternalSubtitleAsync(
        MpvIpcClient ipc, IReadOnlyCollection<string> files, CancellationToken ct)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var wanted = files.Select(Path.GetFullPath).ToList();

        foreach (var track in EnumerateTracks(await ipc.GetPropertyRawAsync("track-list", ct), "sub"))
        {
            if (ReadString(track, "external-filename") is not { Length: > 0 } file) continue;
            if (!track.TryGetProperty("id", out var id) || !id.TryGetInt32(out var trackId)) continue;

            var full = Path.GetFullPath(file);
            if (wanted.Any(w => string.Equals(w, full, comparison))) return trackId;
        }

        return null;
    }

    private static async Task<JsonElement?> ReadTracksAsync(
        MpvIpcClient ipc, bool waitForTracks, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var tracks = await ipc.GetPropertyRawAsync("track-list", ct);
            var loaded = tracks is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0;
            if (loaded || !waitForTracks || attempt >= TrackListAttempts - 1) return tracks;
            await Task.Delay(TrackListRetryDelay, ct);
        }
    }

    /// <summary>Prefers a Japanese track over the selected one: a dub the player picked by language preference must not be what is sent.</summary>
    internal static int? PickAudioIndex(JsonElement? trackList)
    {
        int? selectedJapanese = null, firstJapanese = null, selected = null, first = null;
        var index = 0;

        foreach (var track in EnumerateTracks(trackList, "audio"))
        {
            if (IsTrue(track, "external")) continue;

            var japanese = IsJapanese(ReadString(track, "lang"));
            var isSelected = IsTrue(track, "selected");

            first ??= index;
            if (japanese) firstJapanese ??= index;
            if (isSelected) selected ??= index;
            if (isSelected && japanese) selectedJapanese ??= index;
            index++;
        }

        return selectedJapanese ?? firstJapanese ?? selected ?? first;
    }

    internal static (bool JapaneseSelected, bool MayHaveJapanese) ReadSubtitleLanguages(JsonElement? trackList)
    {
        bool japaneseSelected = false, mayHaveJapanese = false;

        foreach (var track in EnumerateTracks(trackList, "sub"))
        {
            var language = ReadString(track, "lang");
            var japanese = IsJapanese(language);
            if (japanese || string.IsNullOrEmpty(language)) mayHaveJapanese = true;
            if (japanese && IsTrue(track, "selected")) japaneseSelected = true;
        }

        return (japaneseSelected, mayHaveJapanese);
    }

    internal static bool IsJapanese(string? language)
        => language is not null
           && (language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
               || language.StartsWith("jp", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<JsonElement> EnumerateTracks(JsonElement? trackList, string type)
    {
        if (trackList is not { ValueKind: JsonValueKind.Array } list) yield break;

        foreach (var track in list.EnumerateArray())
            if (ReadString(track, "type") == type)
                yield return track;
    }

    private static string? ReadString(JsonElement track, string name)
        => track.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsTrue(JsonElement track, string name)
        => track.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
