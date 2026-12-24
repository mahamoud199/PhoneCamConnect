namespace PhoneCamConnect.Services;

public readonly record struct ImageAdjustments(
    int Brightness = 0,     // -100..+100
    int Contrast = 0,       // -100..+100
    int Saturation = 0,     // -100..+100
    int Warmth = 0,         // -100..+100
    double DigitalZoom = 1.0 // 1.0..4.0
)
{
    public bool IsColorNeutral => Brightness == 0 && Contrast == 0 && Saturation == 0 && Warmth == 0;
    public bool IsIdentity => IsColorNeutral && Math.Abs(DigitalZoom - 1.0) < 0.01;
}

/// Fast BGRA32 rotation (0/90/180/270), horizontal mirror, LUT color grading,
/// digital zoom, fit modes (contain/cover/stretch), and aspect-preserving bilinear scaling
/// so DirectShow (max 1920x1080) always receives valid, undistorted dimensions.
public static class ImageTransform
{
    public static (byte[] Data, int Width, int Height) Apply(
        byte[] src, int width, int height, int rotationDeg, bool mirror)
    {
        int rot = ((rotationDeg % 360) + 360) % 360;
        if (rot == 0 && !mirror) return (src, width, height);

        int dstW = (rot == 90 || rot == 270) ? height : width;
        int dstH = (rot == 90 || rot == 270) ? width : height;
        var dst = new byte[dstW * dstH * 4];

        var srcInts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(src.AsSpan(0, width * height * 4));
        var dstInts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst.AsSpan());

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int rx, ry;
                switch (rot)
                {
                    case 90:
                        rx = height - 1 - y;
                        ry = x;
                        break;
                    case 180:
                        rx = width - 1 - x;
                        ry = height - 1 - y;
                        break;
                    case 270:
                        rx = y;
                        ry = width - 1 - x;
                        break;
                    default:
                        rx = x;
                        ry = y;
                        break;
                }
                // Always mirror horizontally in the FINAL upright orientation (never flip vertically on 90/270!)
                int dx = mirror ? (dstW - 1 - rx) : rx;
                dstInts[ry * dstW + dx] = srcInts[srcRow + x];
            }
        }
        return (dst, dstW, dstH);
    }

    public static byte[] ApplyAdjustments(byte[] src, int width, int height, ImageAdjustments adj)
    {
        int totalPx = width * height;
        int byteCount = totalPx * 4;
        if (adj.IsIdentity || byteCount <= 0 || src.Length < byteCount) return src;

        byte[] working = src;
        if (adj.DigitalZoom > 1.01)
        {
            double zoom = Math.Clamp(adj.DigitalZoom, 1.0, 4.0);
            int cropW = Math.Max(2, (int)Math.Round(width / zoom));
            int cropH = Math.Max(2, (int)Math.Round(height / zoom));
            int x0 = (width - cropW) / 2;
            int y0 = (height - cropH) / 2;
            working = ScaleRegionBilinear(src, width, height, x0, y0, cropW, cropH, width, height);
        }

        if (adj.IsColorNeutral) return working;

        var dst = ReferenceEquals(working, src) ? new byte[byteCount] : working;
        double contrastFactor = (100.0 + Math.Clamp(adj.Contrast, -100, 100)) / 100.0;
        contrastFactor *= contrastFactor;
        double brightOffset = Math.Clamp(adj.Brightness, -100, 100) * 1.28;
        double satFactor = (100.0 + Math.Clamp(adj.Saturation, -100, 100)) / 100.0;
        double warmth = Math.Clamp(adj.Warmth, -100, 100) * 0.45;

        // Precompute per-channel brightness/contrast/warmth LUTs for fast real-time grading.
        var lutB = new byte[256];
        var lutG = new byte[256];
        var lutR = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double baseV = (i - 128.0) * contrastFactor + 128.0 + brightOffset;
            lutB[i] = ClampByte(baseV - warmth);
            lutG[i] = ClampByte(baseV);
            lutR[i] = ClampByte(baseV + warmth);
        }

        bool applySat = Math.Abs(satFactor - 1.0) > 0.01;
        for (int i = 0; i < byteCount; i += 4)
        {
            int b = lutB[working[i]];
            int g = lutG[working[i + 1]];
            int r = lutR[working[i + 2]];
            if (applySat)
            {
                double luma = 0.114 * b + 0.587 * g + 0.299 * r;
                b = ClampByte(luma + (b - luma) * satFactor);
                g = ClampByte(luma + (g - luma) * satFactor);
                r = ClampByte(luma + (r - luma) * satFactor);
            }
            dst[i] = (byte)b;
            dst[i + 1] = (byte)g;
            dst[i + 2] = (byte)r;
            dst[i + 3] = 255;
        }
        return dst;
    }

    public static (byte[] Data, int Width, int Height) ApplyFitMode(
        byte[] src, int width, int height, string fitMode, int targetW, int targetH)
    {
        if (width <= 0 || height <= 0 || targetW <= 0 || targetH <= 0)
            return (src, width, height);

        if (string.Equals(fitMode, "stretch", StringComparison.OrdinalIgnoreCase))
        {
            if (width == targetW && height == targetH) return (src, width, height);
            return (ScaleRegionBilinear(src, width, height, 0, 0, width, height, targetW, targetH), targetW, targetH);
        }
        if (string.Equals(fitMode, "cover", StringComparison.OrdinalIgnoreCase))
        {
            double srcAspect = (double)width / height;
            double dstAspect = (double)targetW / targetH;
            int cropW = width, cropH = height;
            if (srcAspect > dstAspect)
                cropW = Math.Max(2, (int)Math.Round(height * dstAspect) & ~1);
            else if (srcAspect < dstAspect)
                cropH = Math.Max(2, (int)Math.Round(width / dstAspect) & ~1);
            int x0 = (width - cropW) / 2;
            int y0 = (height - cropH) / 2;
            if (x0 == 0 && y0 == 0 && width == targetW && height == targetH)
                return (src, width, height);
            return (ScaleRegionBilinear(src, width, height, x0, y0, cropW, cropH, targetW, targetH), targetW, targetH);
        }

        // Default "contain"
        return FitWithinBounds(src, width, height, targetW, targetH);
    }

    /// Preserves source aspect ratio when clamping rotated/large frames into SharedMemory max bounds.
    public static (byte[] Data, int Width, int Height) FitWithinBounds(
        byte[] src, int width, int height, int maxW, int maxH)
    {
        if (width <= maxW && height <= maxH) return (src, width, height);

        double scale = Math.Min((double)maxW / width, (double)maxH / height);
        int dstW = Math.Max(2, Math.Min(maxW, (int)Math.Round(width * scale) & ~1));
        int dstH = Math.Max(2, Math.Min(maxH, (int)Math.Round(height * scale) & ~1));
        return (ScaleRegionBilinear(src, width, height, 0, 0, width, height, dstW, dstH), dstW, dstH);
    }

    private static byte[] ScaleRegionBilinear(
        byte[] src, int srcW, int srcH,
        int cropX, int cropY, int cropW, int cropH,
        int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        var srcInts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(src.AsSpan(0, srcW * srcH * 4));
        var dstInts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst.AsSpan());

        int maxSx = Math.Min(srcW - 1, cropX + cropW - 1);
        int maxSy = Math.Min(srcH - 1, cropY + cropH - 1);
        long stepX = dstW > 1 ? ((long)Math.Max(0, cropW - 1) << 8) / (dstW - 1) : 0;
        long stepY = dstH > 1 ? ((long)Math.Max(0, cropH - 1) << 8) / (dstH - 1) : 0;

        for (int y = 0; y < dstH; y++)
        {
            long fy = ((long)cropY << 8) + y * stepY;
            int sy0 = Math.Clamp((int)(fy >> 8), 0, srcH - 1);
            int sy1 = Math.Min(sy0 + 1, maxSy);
            int wy = (int)(fy & 0xFF);
            int iwy = 256 - wy;
            int row0 = sy0 * srcW;
            int row1 = sy1 * srcW;
            int dstRow = y * dstW;

            long fx = (long)cropX << 8;
            for (int x = 0; x < dstW; x++, fx += stepX)
            {
                int sx0 = Math.Clamp((int)(fx >> 8), 0, srcW - 1);
                int sx1 = Math.Min(sx0 + 1, maxSx);
                int wx = (int)(fx & 0xFF);
                int iwx = 256 - wx;

                uint c00 = srcInts[row0 + sx0];
                uint c10 = srcInts[row0 + sx1];
                uint c01 = srcInts[row1 + sx0];
                uint c11 = srcInts[row1 + sx1];

                int w00 = iwx * iwy;
                int w10 = wx * iwy;
                int w01 = iwx * wy;
                int w11 = wx * wy;

                uint b = (uint)(((c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 + (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11) >> 16);
                uint g = (uint)((((c00 >> 8) & 0xFF) * w00 + ((c10 >> 8) & 0xFF) * w10 + ((c01 >> 8) & 0xFF) * w01 + ((c11 >> 8) & 0xFF) * w11) >> 16);
                uint r = (uint)((((c00 >> 16) & 0xFF) * w00 + ((c10 >> 16) & 0xFF) * w10 + ((c01 >> 16) & 0xFF) * w01 + ((c11 >> 16) & 0xFF) * w11) >> 16);

                dstInts[dstRow + x] = 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }
        return dst;
    }

    private static byte ClampByte(double v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)v;
}
