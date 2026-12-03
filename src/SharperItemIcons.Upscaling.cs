using System;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private struct CubicSample
        {
            internal readonly int A, B, C, D;
            internal readonly float WeightA, WeightB, WeightC, WeightD;

            internal CubicSample(int position, int sourceLength, int destinationLength)
            {
                float coordinate = (position + 0.5f) * sourceLength / destinationLength - 0.5f;
                int center = (int)Math.Floor(coordinate);
                float phase = coordinate - center;
                float square = phase * phase;
                float cube = square * phase;

                A = ClampSourceIndex(center - 1, sourceLength);
                B = ClampSourceIndex(center, sourceLength);
                C = ClampSourceIndex(center + 1, sourceLength);
                D = ClampSourceIndex(center + 2, sourceLength);
                WeightA = -0.5f * phase + square - 0.5f * cube;
                WeightB = 1f - 2.5f * square + 1.5f * cube;
                WeightC = 0.5f * phase + 2f * square - 1.5f * cube;
                WeightD = -0.5f * square + 0.5f * cube;
            }

            internal Color Evaluate(Color[] pixels, int offset, int stride)
            {
                return pixels[offset + A * stride] * WeightA + pixels[offset + B * stride] * WeightB +
                    pixels[offset + C * stride] * WeightC + pixels[offset + D * stride] * WeightD;
            }

            private static int ClampSourceIndex(int index, int size)
            {
                return Math.Max(0, Math.Min(index, size - 1));
            }
        }

        internal static Color32[] UpscaleInterfacePixels(Color32[] source, int sourceWidth, int sourceHeight,
            int width, int height)
        {
            if (source == null || sourceWidth < 1 || sourceHeight < 1 || source.Length != (long)sourceWidth * sourceHeight ||
                width < sourceWidth || height < sourceHeight || (long)width * height > int.MaxValue)
            {
                throw new ArgumentException("Unexpected dimensions for interface icon pixels.", "source");
            }

            var premultiplied = new Color[source.Length];
            for (int index = 0; index < source.Length; index++)
            {
                var pixel = source[index];
                float opacity = pixel.a / 255f;
                premultiplied[index] = new Color(pixel.r * opacity, pixel.g * opacity, pixel.b * opacity, pixel.a);
            }

            var horizontal = new Color[width * sourceHeight];
            for (int x = 0; x < width; x++)
            {
                var sample = new CubicSample(x, sourceWidth, width);
                for (int y = 0; y < sourceHeight; y++)
                {
                    horizontal[y * width + x] = sample.Evaluate(premultiplied, y * sourceWidth, 1);
                }
            }

            var result = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                var sample = new CubicSample(y, sourceHeight, height);
                for (int x = 0; x < width; x++)
                {
                    var pixel = sample.Evaluate(horizontal, x, width);
                    byte opacity = ToColorByte(pixel.a);
                    if (opacity > 0)
                    {
                        float unpremultiply = 255f / pixel.a;
                        result[y * width + x] = new Color32(ToColorByte(pixel.r * unpremultiply),
                            ToColorByte(pixel.g * unpremultiply), ToColorByte(pixel.b * unpremultiply), opacity);
                    }
                }
            }

            return result;
        }

        private static byte ToColorByte(float value)
        {
            return (byte)(Math.Max(0f, Math.Min(value, 255f)) + 0.5f);
        }

        private static void BleedTransparentInterfaceEdges(Color32[] pixels, int width, int height)
        {
            // Keep alpha at zero, and prevent the final UI sampler from blending an edge into hidden black RGB.
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (pixels[index].a != 0)
                    {
                        continue;
                    }

                    Color32 neighbor = default(Color32);
                    for (int nearbyY = Math.Max(0, y - 1); nearbyY <= Math.Min(height - 1, y + 1); nearbyY++)
                    {
                        for (int nearbyX = Math.Max(0, x - 1); nearbyX <= Math.Min(width - 1, x + 1); nearbyX++)
                        {
                            var candidate = pixels[nearbyY * width + nearbyX];
                            if (candidate.a > neighbor.a)
                            {
                                neighbor = candidate;
                            }
                        }
                    }

                    if (neighbor.a != 0)
                    {
                        pixels[index] = new Color32(neighbor.r, neighbor.g, neighbor.b, 0);
                    }
                }
            }
        }
    }
}
