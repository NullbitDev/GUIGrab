// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

public static class PixelUtils
{
    public const int AnalysisMaxWidth = 160;
    public const int ThumbnailMaxWidth = 260;

    public static BitmapSource CreateFrozenBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            bgra,
            width * 4);
        bmp.Freeze();
        return bmp;
    }

    public static byte[] DownsampleBgraToRgb24(byte[] bgra, int srcW, int srcH, int dstW, int dstH)
    {
        byte[] rgb = new byte[dstW * dstH * 3];
        double scaleX = srcW / (double)dstW;
        double scaleY = srcH / (double)dstH;
        int srcStride = srcW * 4;

        for (int y = 0; y < dstH; y++)
        {
            int sy0 = (int)(y * scaleY);
            int sy1 = Math.Min(srcH, Math.Max(sy0 + 1, (int)((y + 1) * scaleY)));

            for (int x = 0; x < dstW; x++)
            {
                int sx0 = (int)(x * scaleX);
                int sx1 = Math.Min(srcW, Math.Max(sx0 + 1, (int)((x + 1) * scaleX)));

                long rSum = 0, gSum = 0, bSum = 0;
                int count = 0;

                int stepY = Math.Max(1, (sy1 - sy0) / 3);
                int stepX = Math.Max(1, (sx1 - sx0) / 3);

                for (int sy = sy0; sy < sy1; sy += stepY)
                {
                    int row = sy * srcStride;
                    for (int sx = sx0; sx < sx1; sx += stepX)
                    {
                        int idx = row + sx * 4;
                        bSum += bgra[idx];
                        gSum += bgra[idx + 1];
                        rSum += bgra[idx + 2];
                        count++;
                    }
                }

                int di = (y * dstW + x) * 3;
                if (count > 0)
                {
                    rgb[di] = (byte)(rSum / count);
                    rgb[di + 1] = (byte)(gSum / count);
                    rgb[di + 2] = (byte)(bSum / count);
                }
            }
        }

        return rgb;
    }

    public static byte[] ComputeSobelEdges(byte[] rgb, int w, int h)
    {
        byte[] gray = new byte[w * h];
        for (int i = 0, p = 0; i < gray.Length; i++, p += 3)
        {
            gray[i] = (byte)((rgb[p] * 77 + rgb[p + 1] * 150 + rgb[p + 2] * 29) >> 8);
        }

        byte[] edges = new byte[w * h];
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int tl = gray[row - w + x - 1];
                int tc = gray[row - w + x];
                int tr = gray[row - w + x + 1];
                int ml = gray[row + x - 1];
                int mr = gray[row + x + 1];
                int bl = gray[row + w + x - 1];
                int bc = gray[row + w + x];
                int br = gray[row + w + x + 1];

                int gx = -tl + tr - 2 * ml + 2 * mr - bl + br;
                int gy = -tl - 2 * tc - tr + bl + 2 * bc + br;
                int mag = (Math.Abs(gx) + Math.Abs(gy)) >> 2;
                edges[row + x] = (byte)Math.Min(255, mag);
            }
        }

        return edges;
    }

    public static BitmapSource CreateDownscaledThumbnail(byte[] bgra, int srcW, int srcH, int dstW, int dstH)
    {
        byte[] dst = new byte[dstW * dstH * 4];
        double scaleX = srcW / (double)dstW;
        double scaleY = srcH / (double)dstH;
        int srcStride = srcW * 4;
        int dstStride = dstW * 4;

        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Min(srcH - 1, (int)((y + 0.5) * scaleY));
            int srcRow = sy * srcStride;
            int dstRow = y * dstStride;

            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Min(srcW - 1, (int)((x + 0.5) * scaleX));
                int si = srcRow + sx * 4;
                int di = dstRow + x * 4;
                dst[di] = bgra[si];
                dst[di + 1] = bgra[si + 1];
                dst[di + 2] = bgra[si + 2];
                dst[di + 3] = 255;
            }
        }

        var bmp = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgra32, null, dst, dstStride);
        bmp.Freeze();
        return bmp;
    }
}
