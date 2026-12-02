using System;
using System.IO;
using SkiaSharp;

#nullable enable

namespace MCloudServer
{
    public static class ImageUtils
    {
        public static void ResizeFileToJpeg(string inputPath, int targetWidth, string outputPath, int quality = 85)
        {
            using var data = SKData.Create(inputPath)
                ?? throw new InvalidDataException($"Unable to read image file: {inputPath}");
            ResizeToJpeg(data, targetWidth, outputPath, quality);
        }

        public static void ResizeToJpeg(byte[] imageData, int targetWidth, string outputPath, int quality = 85)
        {
            using var data = SKData.CreateCopy(imageData);
            ResizeToJpeg(data, targetWidth, outputPath, quality);
        }

        private static void ResizeToJpeg(SKData data, int targetWidth, string outputPath, int quality)
        {
            if (targetWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(targetWidth));

            using var codec = SKCodec.Create(data)
                ?? throw new InvalidDataException("Unsupported or invalid image data.");

            var rawInfo = codec.Info;
            if (rawInfo.Width <= 0 || rawInfo.Height <= 0)
                throw new InvalidDataException("Image has invalid dimensions.");

            var origin = codec.EncodedOrigin;
            using var decoded = new SKBitmap(new SKImageInfo(rawInfo.Width, rawInfo.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                throw new InvalidDataException($"Failed to decode image: {result}");

            using var sourceImage = SKImage.FromBitmap(decoded);

            var swapsAxes = origin is SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;

            var orientedWidth = swapsAxes ? rawInfo.Height : rawInfo.Width;
            var orientedHeight = swapsAxes ? rawInfo.Width : rawInfo.Height;
            var targetHeight = Math.Max(1, (int)Math.Round((double)orientedHeight * targetWidth / orientedWidth));

            var destInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var surface = SKSurface.Create(destInfo)
                ?? throw new InvalidOperationException("Failed to create Skia surface.");

            var canvas = surface.Canvas;
            canvas.Clear(SKColors.White);
            canvas.Scale((float)targetWidth / orientedWidth, (float)targetHeight / orientedHeight);
            ApplyOriginTransform(canvas, origin, rawInfo.Width, rawInfo.Height);

            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(sourceImage, 0, 0, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            canvas.Flush();

            using var snapshot = surface.Snapshot();
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, quality)
                ?? throw new InvalidOperationException("Failed to encode JPEG image.");

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var fs = File.Open(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoded.SaveTo(fs);
        }

        private static void ApplyOriginTransform(SKCanvas canvas, SKEncodedOrigin origin, int rawWidth, int rawHeight)
        {
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Translate(rawWidth, 0);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.Translate(rawWidth, rawHeight);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Translate(0, rawHeight);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(rawHeight, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(rawHeight, rawWidth);
                    canvas.RotateDegrees(270);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, rawWidth);
                    canvas.RotateDegrees(270);
                    break;
            }
        }
    }
}

#nullable restore
