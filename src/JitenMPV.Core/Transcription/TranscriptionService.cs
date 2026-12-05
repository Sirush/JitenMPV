using System.Diagnostics;
using JitenMPV.Core.Api;
using JitenMPV.Core.Api.Models;
using JitenMPV.Core.Config;
using JitenMPV.Core.Interaction;
using JitenMPV.Core.Media;
using JitenMPV.Core.Mpv;
using JitenMPV.Core.Plus;
using Microsoft.Extensions.Logging;

namespace JitenMPV.Core.Transcription;

public sealed class TranscriptionService(
    JitenApiClient api,
    JitenPlusService plus,
    StatusOverlay status,
    PluginSettings settings,
    ILogger logger,
    TranscriptStore? store = null)
{
    private const int FallbackPartBytes = 4 * 1024 * 1024;
    private const int ProgressDurationMs = 20_000;
    private const int AnnouncementDurationMs = 5_000;
    private const int HintDurationMs = 9_000;
    private const int MaxConsecutivePollFailures = 5;
    private const string UnreadableReason = "unreadable";

    /// <summary>The server allows 30 polls a minute across all of an account's clients.</summary>
    private static readonly TimeSpan FastPollDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SlowPollDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FastPollWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(3);
    private static readonly TimeSpan RemoteDeleteTimeout = TimeSpan.FromSeconds(10);

    private readonly TranscriptStore _store = store ?? new TranscriptStore(TranscriptStore.DefaultDirectory, logger);
    private volatile PluginSettings _settings = settings;
    private volatile string? _lastProgress;
    private int _running;

    private enum WaitOutcome { Finished, Gone }

    public event Action<bool>? RunningChanged;

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public void UpdateSettings(PluginSettings newSettings) => _settings = newSettings;

    public async Task RequestAsync(MpvIpcClient ipc, CancellationToken ct)
    {
        if (!plus.Current.IsActive)
        {
            await AnnounceAsync(ipc, TranscriptionText.NeedsJitenPlus, ct);
            return;
        }

        if (!TryBegin())
        {
            await AnnounceAsync(ipc, TranscriptionText.AlreadyRunning, ct);
            return;
        }

        try
        {
            await RunGuardedAsync(ipc, quiet: false, () => TranscribeCurrentFileAsync(ipc, ct), ct);
        }
        finally
        {
            End();
        }
    }

    /// <summary>Loads the transcript saved for the file that just opened, or picks a job left unfinished back up; says nothing when it fails, since nobody asked for it.</summary>
    public async Task OnFileChangedAsync(MpvIpcClient ipc, CancellationToken ct)
    {
        var (target, _) = await TranscriptionTargetProbe.ReadAsync(ipc, logger, waitForTracks: true, ct);
        if (target is null) return;

        if (!_store.HasRecords)
        {
            await ShowHintAsync(ipc, target, ct);
            return;
        }

        string key;
        try
        {
            key = await TranscriptStore.ComputeKeyAsync(target.VideoPath, target.AudioIndex, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not identify {Path} for its transcript", target.VideoPath);
            return;
        }

        var record = _store.Load(key);
        if (record is null)
        {
            await ShowHintAsync(ipc, target, ct);
            return;
        }

        if (record.IsDone && File.Exists(_store.SubtitlePath(key)))
        {
            if (_settings.TranscriptionAutoLoad)
                await LoadSubtitleAsync(ipc, target, key, record, select: !target.JapaneseSubtitleSelected, ct);
            return;
        }

        if (!TryBegin()) return;
        try
        {
            await RunGuardedAsync(ipc, quiet: true, () => AwaitResultAsync(ipc, target, key, record, ct), ct);
        }
        finally
        {
            End();
        }
    }

    private async Task TranscribeCurrentFileAsync(MpvIpcClient ipc, CancellationToken ct)
    {
        var (target, problem) = await TranscriptionTargetProbe.ReadAsync(ipc, logger, waitForTracks: false, ct);
        if (target is null)
        {
            await AnnounceAsync(ipc, TranscriptionText.Problem(problem), ct);
            return;
        }

        var key = await TranscriptStore.ComputeKeyAsync(target.VideoPath, target.AudioIndex, ct);
        var record = _store.Load(key);

        if (record is { IsDone: true } && File.Exists(_store.SubtitlePath(key)))
        {
            await LoadSubtitleAsync(ipc, target, key, record, select: true, ct);
            await AnnounceAsync(ipc, TranscriptionText.TranscriptLoaded, ct);
            return;
        }

        if (record is not null && await AwaitResultAsync(ipc, target, key, record, ct) != WaitOutcome.Gone)
            return;

        record = await UploadAsync(ipc, target, key, ct);
        if (record is not null)
            await AwaitResultAsync(ipc, target, key, record, ct);
    }

    /// <returns>The record of the queued job, or null when it never got that far; the reason has then been shown.</returns>
    private async Task<TranscriptRecord?> UploadAsync(
        MpvIpcClient ipc, TranscriptionTarget target, string key, CancellationToken ct)
    {
        var ffmpegPath = (await FfmpegLocator.ResolveAsync(_settings.FfmpegPath, ct))?.ExecutablePath;
        if (ffmpegPath is null)
        {
            await AnnounceAsync(ipc, TranscriptionText.FfmpegMissing, ct);
            return null;
        }

        using var temp = new MediaTempFiles(logger);
        ReportProgress(ipc, TranscriptionText.ExtractingAudio(0), ct);

        var extractor = new TranscriptionAudioExtractor(new FfmpegRunner(ffmpegPath, logger), logger);
        var audioPath = await extractor.ExtractAsync(
            target, temp.Directory,
            fraction => ReportProgress(ipc, TranscriptionText.ExtractingAudio(fraction), ct), ct);

        var totalBytes = audioPath is null ? 0 : new FileInfo(audioPath).Length;
        if (audioPath is null || totalBytes == 0)
        {
            await AnnounceAsync(ipc, TranscriptionText.ExtractionFailed, ct);
            return null;
        }

        logger.LogInformation("Extracted {Bytes} bytes of audio from {Path}", totalBytes, target.VideoPath);
        ReportProgress(ipc, TranscriptionText.UploadingAudio(0), ct);

        var partBytes = (await api.GetTranscriptionLimitsAsync(ct))?.PartBytes is > 0 and var allowed
            ? allowed
            : FallbackPartBytes;

        var started = await api.StartTranscriptionAsync(new TranscriptionStartRequest
        {
            Title = target.Title,
            DurationSeconds = target.DurationSeconds,
            TotalBytes = totalBytes
        }, ct);

        if (started.Value is not { Id.Length: > 0 } session)
        {
            await AnnounceAsync(ipc, RefusalText(started.Refusal), ct);
            return null;
        }

        var queued = false;
        try
        {
            var upload = Stopwatch.StartNew();
            var refusal = await SendPartsAsync(ipc, session.Id, audioPath, totalBytes, partBytes, ct);
            if (refusal is null)
                logger.LogInformation("Uploaded {Bytes} bytes of audio in {Seconds:0.0} s ({Rate:0} KB/s)",
                    totalBytes, upload.Elapsed.TotalSeconds,
                    totalBytes / 1024.0 / Math.Max(0.001, upload.Elapsed.TotalSeconds));

            refusal ??= await api.FinishTranscriptionAsync(session.Id, totalBytes, ct);
            if (refusal is not null)
            {
                await AnnounceAsync(ipc, RefusalText(refusal), ct);
                return null;
            }

            queued = true;
        }
        finally
        {
            if (!queued) await DeleteRemoteAsync(session.Id);
        }

        var record = new TranscriptRecord
        {
            TranscriptionId = session.Id,
            Title = target.Title,
            VideoPath = target.VideoPath,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _store.Save(key, record);
        return record;
    }

    private async Task<TranscriptionRefusal?> SendPartsAsync(
        MpvIpcClient ipc, string id, string audioPath, long totalBytes, int partBytes, CancellationToken ct)
    {
        await using var audio = new FileStream(
            audioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        var buffer = new byte[partBytes];
        long offset = 0;

        for (var number = 0; ; number++)
        {
            var read = await audio.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            if (read == 0) return null;

            if (await api.UploadTranscriptionPartAsync(id, number, offset, buffer, read, ct) is { } refusal)
                return refusal;

            offset += read;
            ReportProgress(ipc, TranscriptionText.UploadingAudio((double)offset / totalBytes), ct);
        }
    }

    private async Task<WaitOutcome> AwaitResultAsync(
        MpvIpcClient ipc, TranscriptionTarget target, string key, TranscriptRecord record, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var failures = 0;

        while (true)
        {
            TranscriptionReply<TranscriptionItem> reply = default;
            try
            {
                reply = await api.GetTranscriptionAsync(record.TranscriptionId, ct);
            }
            catch (Exception ex) when (IsNetworkFailure(ex, ct))
            {
                logger.LogDebug(ex, "Polling transcription {Id} failed", record.TranscriptionId);
            }

            if (reply.Refusal?.Code == TranscriptionRefusalCodes.NotFound)
            {
                _store.Delete(key);
                return WaitOutcome.Gone;
            }

            if (reply.Value is not { } item)
            {
                if (++failures >= MaxConsecutivePollFailures)
                {
                    await AnnounceAsync(ipc, TranscriptionText.StillWaiting, ct);
                    return WaitOutcome.Finished;
                }
            }
            else
            {
                failures = 0;
                switch (item.Status)
                {
                    case TranscriptionStatuses.Done:
                        logger.LogInformation("Transcription {Id} was ready {Seconds:0.0} s after the wait began",
                            record.TranscriptionId, waited.Elapsed.TotalSeconds);
                        await CompleteAsync(ipc, target, key, record, item, ct);
                        return WaitOutcome.Finished;

                    case TranscriptionStatuses.Failed:
                        _store.Delete(key);
                        await AnnounceAsync(ipc, item.FailureReason == UnreadableReason
                            ? TranscriptionText.Unreadable
                            : TranscriptionText.Failed, ct);
                        return WaitOutcome.Finished;
                }

                ReportProgress(ipc, item.Status == TranscriptionStatuses.Queued
                    ? TranscriptionText.Queued
                    : TranscriptionText.Transcribing, ct, repeat: true);
            }

            if (waited.Elapsed > MaxWait)
            {
                await AnnounceAsync(ipc, TranscriptionText.StillWaiting, ct);
                return WaitOutcome.Finished;
            }

            await Task.Delay(waited.Elapsed < FastPollWindow ? FastPollDelay : SlowPollDelay, ct);
        }
    }

    private async Task CompleteAsync(
        MpvIpcClient ipc, TranscriptionTarget target, string key, TranscriptRecord record,
        TranscriptionItem item, CancellationToken ct)
    {
        if (item.LineCount == 0)
        {
            _store.Delete(key);
            await AnnounceAsync(ipc, TranscriptionText.NoSpeech, ct);
            return;
        }

        var srt = await api.DownloadTranscriptionSrtAsync(record.TranscriptionId, ct);
        if (string.IsNullOrWhiteSpace(srt))
        {
            _store.Delete(key);
            await AnnounceAsync(ipc, TranscriptionText.Failed, ct);
            return;
        }

        _store.WriteSubtitle(key, srt);
        record.Status = TranscriptRecord.Done;
        _store.Save(key, record);
        logger.LogInformation("Transcript of {Lines} lines saved for {Path}", item.LineCount, target.VideoPath);

        if (!await TranscriptionTargetProbe.IsStillPlayingAsync(ipc, target, ct))
        {
            await AnnounceAsync(ipc, TranscriptionText.TranscriptSaved, ct);
            return;
        }

        await LoadSubtitleAsync(ipc, target, key, record, select: true, ct);
        await AnnounceAsync(ipc, TranscriptionText.TranscriptLoaded, ct);
    }

    private async Task LoadSubtitleAsync(
        MpvIpcClient ipc, TranscriptionTarget target, string key, TranscriptRecord record,
        bool select, CancellationToken ct)
    {
        var cached = _store.SubtitlePath(key);
        var file = ResolveSubtitleFile(target, key, record, cached);

        string[] known = record.BesidePath is { } beside ? [cached, beside] : [cached];
        if (await TranscriptionTargetProbe.FindExternalSubtitleAsync(ipc, known, ct) is { } trackId)
        {
            if (select) await ipc.SetPropertyAsync("sid", trackId, ct);
            return;
        }

        if (await ipc.SubAddAsync(file, select, TranscriptionText.TrackTitle, "ja", ct) is { } error)
            logger.LogWarning("mpv could not load the transcript {Path}: {Error}", file, error);
    }

    /// <summary>The copy beside the video is a convenience; the cached file stays the one that is always there.</summary>
    private string ResolveSubtitleFile(
        TranscriptionTarget target, string key, TranscriptRecord record, string cached)
    {
        if (!_settings.TranscriptionSaveBesideVideo) return cached;

        try
        {
            var beside = record.BesidePath ?? PickBesidePath(target.VideoPath);
            if (!File.Exists(beside))
                File.Copy(cached, beside, overwrite: true);

            if (record.BesidePath != beside)
            {
                record.BesidePath = beside;
                _store.Save(key, record);
            }

            return beside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save the transcript beside {Path}", target.VideoPath);
            return cached;
        }
    }

    /// <summary>A name mpv's subtitle auto-loading recognises as Japanese, unless another file already has it.</summary>
    private static string PickBesidePath(string videoPath)
    {
        var stem = Path.Combine(
            Path.GetDirectoryName(videoPath) ?? "", Path.GetFileNameWithoutExtension(videoPath));
        var plain = stem + ".ja.srt";
        return File.Exists(plain) ? stem + ".jiten.ja.srt" : plain;
    }

    private async Task ShowHintAsync(MpvIpcClient ipc, TranscriptionTarget target, CancellationToken ct)
    {
        var current = _settings;
        if (!current.StatusOverlayEnabled || !plus.Current.IsActive) return;
        if (target.MayHaveJapaneseSubtitles || _store.HintShown) return;
        if (TranscriptionText.Hint(current.KeybindTranscribe, current.TranscriptionButtonEnabled) is not { } hint)
            return;

        _store.MarkHintShown();
        await status.ShowAsync(ipc, hint, HintDurationMs, ct);
    }

    private async Task RunGuardedAsync(MpvIpcClient ipc, bool quiet, Func<Task> action, CancellationToken ct)
    {
        string message;
        try
        {
            await action();
            return;
        }
        catch (JitenPlusRequiredException ex)
        {
            plus.MarkRevoked(ex.Message);
            message = TranscriptionText.NeedsJitenPlus;
        }
        catch (JitenApiKeyRejectedException)
        {
            message = TranscriptionText.ApiKeyRejected;
        }
        catch (Exception ex) when (IsNetworkFailure(ex, ct))
        {
            logger.LogWarning(ex, "Transcription stopped: Jiten could not be reached");
            message = TranscriptionText.Unreachable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Transcription stopped on a file error");
            message = TranscriptionText.Failed;
        }

        if (!quiet) await AnnounceAsync(ipc, message, ct);
    }

    private static bool IsNetworkFailure(Exception ex, CancellationToken ct)
        => ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private static string RefusalText(TranscriptionRefusal? refusal)
        => refusal is null ? TranscriptionText.Failed : TranscriptionText.Refused(refusal);

    private async Task DeleteRemoteAsync(string id)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RemoteDeleteTimeout);
            await api.DeleteTranscriptionAsync(id, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not remove the unfinished transcription {Id}", id);
        }
    }

    /// <param name="repeat">Shows the message again even when it is the one already up, to outlast the overlay's own timeout.</param>
    private void ReportProgress(MpvIpcClient ipc, string message, CancellationToken ct, bool repeat = false)
    {
        if (!repeat && _lastProgress == message) return;
        _lastProgress = message;
        _ = TaskHelper.RunSafe(
            () => status.ShowAsync(ipc, message, ProgressDurationMs, ct), logger, "Show transcription progress");
    }

    /// <summary>Falls back to mpv's own message line when the status overlay is switched off: the outcome of a request has to be seen.</summary>
    private async Task AnnounceAsync(MpvIpcClient ipc, string message, CancellationToken ct)
    {
        _lastProgress = null;
        logger.LogInformation("Transcription: {Message}", message);

        if (_settings.StatusOverlayEnabled)
            await status.ShowAsync(ipc, message, AnnouncementDurationMs, ct);
        else
            await ipc.ShowTextAsync(message, AnnouncementDurationMs, ct);
    }

    private bool TryBegin()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        RunningChanged?.Invoke(true);
        return true;
    }

    private void End()
    {
        Volatile.Write(ref _running, 0);
        RunningChanged?.Invoke(false);
    }
}
