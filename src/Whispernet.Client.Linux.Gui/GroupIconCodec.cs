using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;

namespace Whispernet.Client.Linux.Gui;

/// <summary>
/// Pure-managed image converter using Sdcb.SimdCodecs for group icons:
/// - Upload: decodes any supported image, center-crops & downscales to 64x64, and encodes to WebP.
/// - Receive: decodes manifest WebP bytes and converts to JPEG for Aprillz.MewUI rendering.
/// </summary>
public static class GroupIconCodec
{
    public const int IconSizePx = 64;
    public const int MaxWebpBytes = 32_768;

    public static byte[] ConvertTo64x64Webp(byte[] sourceImageBytes)
    {
        ArgumentNullException.ThrowIfNull(sourceImageBytes);
        if (sourceImageBytes.Length == 0)
        {
            throw new ArgumentException("Source image is empty.", nameof(sourceImageBytes));
        }

        using PixelBuffer decoded = ImageCodecs.Decode(
            sourceImageBytes,
            PixelFormat.Rgba32,
            new DecodeOptions { ApplyOrientation = true });

        byte[] resizedRgba = CenterCropAndResizeRgba32(
            decoded.Pixels,
            decoded.Width,
            decoded.Height,
            decoded.Stride,
            IconSizePx,
            IconSizePx);

        byte[] webpBytes = ImageCodecs.Encode(
            resizedRgba,
            IconSizePx,
            IconSizePx,
            PixelFormat.Rgba32,
            ImageFormat.Webp);

        if (webpBytes.Length > MaxWebpBytes)
        {
            throw new InvalidOperationException($"Encoded 64x64 WebP icon ({webpBytes.Length} bytes) exceeds {MaxWebpBytes} bytes.");
        }

        return webpBytes;
    }

    public static byte[] ConvertWebpToJpeg(byte[] webpBytes)
    {
        ArgumentNullException.ThrowIfNull(webpBytes);
        if (webpBytes.Length == 0)
        {
            throw new ArgumentException("WebP icon bytes are empty.", nameof(webpBytes));
        }

        using PixelBuffer decoded = ImageCodecs.Decode(webpBytes, PixelFormat.Rgba32);
        byte[] opaqueRgba = CompositeOverDarkBackground(
            decoded.Pixels,
            decoded.Width,
            decoded.Height,
            decoded.Stride,
            bgR: 30,
            bgG: 31,
            bgB: 34);

        return ImageCodecs.Encode(
            opaqueRgba,
            decoded.Width,
            decoded.Height,
            PixelFormat.Rgba32,
            ImageFormat.Jpeg);
    }

    private static byte[] CenterCropAndResizeRgba32(
        ReadOnlySpan<byte> src,
        int srcW,
        int srcH,
        int srcStride,
        int dstW,
        int dstH)
    {
        int cropSize = Math.Min(srcW, srcH);
        int cropX = (srcW - cropSize) / 2;
        int cropY = (srcH - cropSize) / 2;

        byte[] dst = new byte[dstW * dstH * 4];
        for (int y = 0; y < dstH; y++)
        {
            double sy = cropY + ((y + 0.5) * cropSize / dstH) - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            double fy = Math.Clamp(sy - y0, 0.0, 1.0);

            int row0 = y0 * srcStride;
            int row1 = y1 * srcStride;

            for (int x = 0; x < dstW; x++)
            {
                double sx = cropX + ((x + 0.5) * cropSize / dstW) - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                double fx = Math.Clamp(sx - x0, 0.0, 1.0);

                int i00 = row0 + x0 * 4;
                int i10 = row0 + x1 * 4;
                int i01 = row1 + x0 * 4;
                int i11 = row1 + x1 * 4;

                int dstIdx = (y * dstW + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    double top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * fx;
                    double bot = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * fx;
                    dst[dstIdx + c] = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * fy), 0, 255);
                }
            }
        }

        return dst;
    }

    private static byte[] CompositeOverDarkBackground(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int stride,
        byte bgR,
        byte bgG,
        byte bgB)
    {
        byte[] dst = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sIdx = srcRow + x * 4;
                int dIdx = dstRow + x * 4;
                byte a = src[sIdx + 3];
                if (a == 255)
                {
                    dst[dIdx] = src[sIdx];
                    dst[dIdx + 1] = src[sIdx + 1];
                    dst[dIdx + 2] = src[sIdx + 2];
                    dst[dIdx + 3] = 255;
                }
                else
                {
                    int invA = 255 - a;
                    dst[dIdx] = (byte)((src[sIdx] * a + bgR * invA) / 255);
                    dst[dIdx + 1] = (byte)((src[sIdx + 1] * a + bgG * invA) / 255);
                    dst[dIdx + 2] = (byte)((src[sIdx + 2] * a + bgB * invA) / 255);
                    dst[dIdx + 3] = 255;
                }
            }
        }
        return dst;
    }
}
