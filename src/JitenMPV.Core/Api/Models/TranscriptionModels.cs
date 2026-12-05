using System.Text.Json.Serialization;

namespace JitenMPV.Core.Api.Models;

public sealed class TranscriptionStartRequest
{
    [JsonPropertyName("source")] public string Source { get; set; } = "mpv";
    [JsonPropertyName("method")] public string Method { get; set; } = "whole";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("durationSeconds")] public double DurationSeconds { get; set; }
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
}

public sealed class TranscriptionStartResponse
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
}

public sealed class TranscriptionFinishRequest
{
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
}

public sealed class TranscriptionItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("lineCount")] public int LineCount { get; set; }
    [JsonPropertyName("failureReason")] public string? FailureReason { get; set; }
}

public sealed class TranscriptionListResponse
{
    [JsonPropertyName("limits")] public TranscriptionLimits? Limits { get; set; }
}

public sealed class TranscriptionLimits
{
    [JsonPropertyName("partBytes")] public int PartBytes { get; set; }
}

public static class TranscriptionStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

public static class TranscriptionRefusalCodes
{
    public const string NotFound = "not-found";
    public const string FairUse = "fair-use";
    public const string TooLong = "too-long";
    public const string TooLarge = "too-large";
    public const string TooManyWaiting = "too-many-waiting";
    public const string StorageFull = "storage-full";
    public const string MethodUnavailable = "method-unavailable";
}

/// <param name="Code">The server's own code, or <c>http-&lt;status&gt;</c> when the body carried none.</param>
public sealed record TranscriptionRefusal(string Code, string? Message, int? RetryAfterSeconds);

public readonly record struct TranscriptionReply<T>(T? Value, TranscriptionRefusal? Refusal) where T : class
{
    public bool Succeeded => Refusal is null && Value is not null;
}
