using System;
using System.IO;
using FlickSnap.VideoSDK.Composition;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Media;
using FlickSnap.VideoSDK.Model;
using FlickSnap.VideoSDK.Playback;
using FlickSnap.VideoSDK.Render;
using SkiaSharp;
using Xunit;

namespace FlickSnap.VideoSDK.Tests
{
    /// <summary>
    /// The frame crop (<see cref="OutputSettings.Crop"/>): insets cut off the whole composed
    /// picture. Pins the pixel window (even sizes, the whole canvas without a crop), that composing
    /// through the window is a pure cut (the kept pixels are the full compose's pixels, nothing
    /// rescaled), the session write and its undo, validation, the round trip, and the rendered
    /// file's size.
    /// </summary>
    [Collection("HardwareFrames")]
    public class FrameCropTests
    {
        private static OutputSettings Output(int w, int h, CropRect crop = null) => new OutputSettings
        {
            WidthPx = w,
            HeightPx = h,
            FpsNum = 30,
            FpsDen = 1,
            SampleRate = 48000,
            Crop = crop,
        };

        [Fact]
        public void No_crop_keeps_the_whole_canvas()
        {
            Assert.Equal(new FrameWindow(0, 0, 1920, 1080), FrameCrop.Resolve(Output(1920, 1080)));
            Assert.Equal(new FrameWindow(0, 0, 1920, 1080), FrameCrop.Resolve(Output(1920, 1080, new CropRect())));
        }

        [Fact]
        public void One_percent_off_the_top_cuts_one_percent_of_the_rows()
        {
            var window = FrameCrop.Resolve(Output(1920, 1080, new CropRect { Top = 0.01 }));

            // 10.8 rows round to 11; 1069 kept rows round down to even
            Assert.Equal(new FrameWindow(0, 11, 1920, 1068), window);
        }

        [Fact]
        public void Every_crop_keeps_even_dimensions_inside_the_canvas()
        {
            var rng = new Random(7);
            for (int i = 0; i < 500; i++)
            {
                int w = rng.Next(2, 4000), h = rng.Next(2, 4000);
                var crop = new CropRect
                {
                    Left = rng.NextDouble() * 0.5,
                    Right = rng.NextDouble() * 0.45,
                    Top = rng.NextDouble() * 0.5,
                    Bottom = rng.NextDouble() * 0.45,
                };
                var win = FrameCrop.Resolve(Output(w, h, crop));
                Assert.True(win.Width >= Math.Min(2, w) && win.Height >= Math.Min(2, h), $"{w}x{h} -> {win}");
                if (w >= 2)
                    Assert.Equal(0, win.Width % 2);
                if (h >= 2)
                    Assert.Equal(0, win.Height % 2);
                Assert.InRange(win.X, 0, w - win.Width);
                Assert.InRange(win.Y, 0, h - win.Height);
            }
        }

        [Fact]
        public void Composing_through_the_window_is_a_pure_cut()
        {
            // a canvas with a distinct picture in every quadrant
            var project = new Project { Output = Output(64, 48) };
            var track = new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video };
            project.Tracks.Add(track);
            void Solid(string color, double x, double y) => project.Items.Add(new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                DurationTicks = 10_000_000,
                Content = new ShapeContent { Kind = ShapeKind.Rectangle, Fill = true, FillColor = color, StrokeWidth = 0, CornerRadius = 0 },
                Transform = new Transform { X = x, Y = y, Scale = 0.5, ScaleY = 0.5 },
            });
            Solid("#FFFF0000", 0.25, 0.25);
            Solid("#FF00FF00", 0.75, 0.25);
            Solid("#FF0000FF", 0.25, 0.75);
            Solid("#FFFFFF00", 0.75, 0.75);
            project.Normalize();

            using var full = SKSurface.Create(new SKImageInfo(64, 48, SKColorType.Bgra8888, SKAlphaType.Premul));
            FrameComposer.Compose(project, 0, null, full.Canvas, 64, 48);
            using var fullImage = full.Snapshot();
            using var fullPixels = SKBitmap.FromImage(fullImage);

            project.Output.Crop = new CropRect { Left = 0.25, Top = 0.125, Right = 0.125, Bottom = 0.25 };
            var win = FrameCrop.Resolve(project.Output);
            Assert.Equal(new FrameWindow(16, 6, 40, 30), win);

            using var cut = SKSurface.Create(new SKImageInfo(win.Width, win.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            cut.Canvas.Translate(-win.X, -win.Y);
            FrameComposer.Compose(project, 0, null, cut.Canvas, 64, 48);
            using var cutImage = cut.Snapshot();
            using var cutPixels = SKBitmap.FromImage(cutImage);

            for (int y = 0; y < win.Height; y++)
            {
                for (int x = 0; x < win.Width; x++)
                    Assert.Equal(fullPixels.GetPixel(x + win.X, y + win.Y), cutPixels.GetPixel(x, y));
            }
        }

        [Fact]
        public void Session_writes_the_crop_as_one_undoable_step()
        {
            var project = new Project { Output = Output(1920, 1080) };
            var session = new EditorSession(project, null, null);

            Assert.True(session.SetFrameCrop(new CropRect { Top = 0.01 }));
            Assert.Equal(0.01, session.Project.Output.Crop.Top);
            Assert.True(session.CanUndo);

            // no change, no write
            Assert.False(session.SetFrameCrop(new CropRect { Top = 0.01 }));

            session.Undo();
            Assert.Null(session.Project.Output.Crop);
        }

        [Fact]
        public void Session_stores_no_crop_as_null_and_holds_each_axis_in_range()
        {
            var session = new EditorSession(new Project { Output = Output(100, 100) }, null, null);

            session.SetFrameCrop(new CropRect { Left = 0.9, Right = 0.9, Top = double.NaN, Bottom = -1 });
            var crop = session.Project.Output.Crop;
            Assert.Equal(Project.MaxFrameCropSum, crop.Left + crop.Right, 9);
            Assert.Equal(0, crop.Top);
            Assert.Equal(0, crop.Bottom);
            Assert.Empty(session.Project.Validate());

            session.SetFrameCrop(new CropRect());
            Assert.Null(session.Project.Output.Crop);
        }

        [Fact]
        public void Validate_rejects_a_crop_out_of_range_and_the_file_keeps_it()
        {
            var project = new Project { Output = Output(100, 100, new CropRect { Left = 0.6, Right = 0.6 }) };
            Assert.Contains(project.Validate(), e => e.Contains("Output crop"));

            project.Output.Crop = new CropRect { Left = 0.1, Top = 0.2, Right = 0.05, Bottom = 0.15 };
            var back = Project.FromJson(project.ToJson()).Output.Crop;
            Assert.Equal(0.1, back.Left);
            Assert.Equal(0.2, back.Top);
            Assert.Equal(0.05, back.Right);
            Assert.Equal(0.15, back.Bottom);
        }

        [Fact]
        public void Render_encodes_only_the_window()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

            var project = new Project { Output = Output(64, 64, new CropRect { Right = 0.5, Top = 0.25 }) };
            var track = new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video };
            project.Tracks.Add(track);
            project.Items.Add(new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                DurationTicks = 10_000_000 / 3,
                Content = new SolidContent { Color = "#FFFF0000" },
            });

            string path = Path.Combine(Path.GetTempPath(), $"flicksnap-framecrop-test-{Guid.NewGuid():N}.mp4");
            try
            {
                var result = RenderJob.Run(project, path, new RenderJobOptions { PreferGpu = false }, null);
                Assert.Equal(RenderOutcome.Completed, result.Outcome);

                var v = Assert.Single(MediaProbe.ProbeDetailed(path).VideoStreams);
                Assert.Equal(32, v.Width);
                Assert.Equal(48, v.Height);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
