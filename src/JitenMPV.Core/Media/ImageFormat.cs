using Microsoft.Extensions.Logging;

namespace JitenMPV.Core.Media;

public sealed record ImageFormat(string Label, string Encoder, string Extension, string ContentType)
{
    public static readonly ImageFormat WebP = new("WebP", "libwebp", "webp", "image/webp");
    public static readonly ImageFormat Jpeg = new("JPEG", "mjpeg", "jpg", "image/jpeg");
    public static readonly ImageFormat Png = new("PNG", "png", "png", "image/png");

    public const string AnimatedWebpEncoder = "libwebp_anim";

    public bool IsLossless => this == Png;

    /// WebP when this ffmpeg has libwebp; otherwise one of the encoders every build ships, which the
    /// server re-encodes to WebP at upload anyway. Lossless quality keeps PNG so that re-encode
    /// stays the only lossy step.
    public static async Task<ImageFormat> SelectAsync(FfmpegRunner ffmpeg, ILogger logger, int quality, CancellationToken ct)
    {
        if (await FfmpegEncoders.IsAvailableAsync(ffmpeg, WebP.Encoder, logger, ct)) return WebP;
        return quality >= 100 ? Png : Jpeg;
    }

    public static ImageFormat FallbackFor(int quality) => quality >= 100 ? Png : Jpeg;

    /// A libwebp build gap surfaces either as an unknown encoder or, on builds where no codec
    /// carries the option at all, as ffmpeg rejecting -lossless before it ever names the encoder.
    public static bool IsMissingWebpError(string stderr)
        => FfmpegEncoders.IsMissingEncoderError(stderr, WebP.Encoder)
           || FfmpegEncoders.IsMissingEncoderError(stderr, AnimatedWebpEncoder)
           || stderr.Contains("Unrecognized option 'lossless'", StringComparison.OrdinalIgnoreCase);
}
