using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JitenMPV.Core.Config;
using Microsoft.Extensions.Logging;

namespace JitenMPV.Core.Transcription;

public sealed class TranscriptRecord
{
    public const string Pending = "pending";
    public const string Done = "done";

    [JsonPropertyName("transcription_id")] public string TranscriptionId { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = Pending;
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("video_path")] public string VideoPath { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("beside_path")] public string? BesidePath { get; set; }

    [JsonIgnore] public bool IsDone => Status == Done;
}

/// <summary>One record and one subtitle file per transcribed file, never a shared index: several plugin processes write here at once.</summary>
public sealed class TranscriptStore(string directory, ILogger logger)
{
    private const int KeySampleBytes = 1024 * 1024;
    private const string HintMarker = "hint-shown";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultDirectory => Path.Combine(AppPaths.AppDir, "transcripts");

    public bool HasRecords
    {
        get
        {
            try
            {
                return Directory.Exists(directory)
                       && Directory.EnumerateFiles(directory, "*.json").Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public bool HintShown => File.Exists(Path.Combine(directory, HintMarker));

    public void MarkHintShown()
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, HintMarker), "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not record that the transcription hint was shown");
        }
    }

    public string SubtitlePath(string key) => Path.Combine(directory, key + ".ja.srt");

    private string RecordPath(string key) => Path.Combine(directory, key + ".json");

    public TranscriptRecord? Load(string key)
    {
        try
        {
            var path = RecordPath(key);
            if (!File.Exists(path)) return null;

            var record = JsonSerializer.Deserialize<TranscriptRecord>(File.ReadAllText(path), JsonOptions);
            return string.IsNullOrEmpty(record?.TranscriptionId) ? null : record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not read the transcript record {Key}", key);
            return null;
        }
    }

    public void Save(string key, TranscriptRecord record)
        => WriteAtomically(RecordPath(key), JsonSerializer.Serialize(record, JsonOptions));

    public void WriteSubtitle(string key, string srt) => WriteAtomically(SubtitlePath(key), srt);

    public void Delete(string key)
    {
        foreach (var path in new[] { RecordPath(key), SubtitlePath(key) })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not delete {Path}", path);
            }
        }
    }

    private void WriteAtomically(string path, string content)
    {
        Directory.CreateDirectory(directory);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Hashes the size and both ends of the file, so a renamed or moved video keeps its transcript; the audio track is part of the key because each track has its own.</summary>
    public static async Task<string> ComputeKeyAsync(string videoPath, int audioIndex, CancellationToken ct)
    {
        await using var stream = new FileStream(
            videoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            81920, FileOptions.Asynchronous);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(length, stream.Length);
        hash.AppendData(length);

        var buffer = new byte[KeySampleBytes];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        hash.AppendData(buffer, 0, read);

        if (stream.Length > KeySampleBytes)
        {
            stream.Seek(Math.Max(KeySampleBytes, stream.Length - KeySampleBytes), SeekOrigin.Begin);
            read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            hash.AppendData(buffer, 0, read);
        }

        var digest = Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16));
        return $"{digest}-a{audioIndex}";
    }
}
