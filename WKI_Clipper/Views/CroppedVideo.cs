using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WKI_Clipper.Views;

/// <summary>
/// Shows a video without the stripe WPF leaves at its right or bottom edge. An encoder that works in blocks (AMD's HEVC: 64x16)
/// writes 1088 rows for 1080 and says in the file which of them are picture. For a clip with limited range MediaElement ignores
/// that and shows all of them, the surplus ones black or green. Any other video is laid out as if this element were not there
/// (Stretch.Uniform). A clip marked as turned needs no exception: WPF shows it unturned, with the stripe at the same edges.
/// </summary>
internal sealed class CroppedVideo : Decorator
{
    /// <summary>Blocks are at most 64 pixels wide: anything beyond that is no surplus but another picture.</summary>
    private const int LargestBlock = 64;
    /// <summary>
    /// The rows (columns) next to the stripe are already mixed with it when WPF converts and scales the picture, so they go
    /// too; the rest fills their place, two in a thousand larger.
    /// </summary>
    private const int Mixed = 2;

    private readonly MediaElement _video;
    private Size _fileSize;

    public CroppedVideo(MediaElement video)
    {
        Child = _video = video;
        video.MediaOpened += (_, _) => InvalidateMeasure();
    }

    /// <summary>The picture size the mp4 states; left alone (0x0) when it is unknown.</summary>
    public Size FileSize
    {
        get => _fileSize;
        set { _fileSize = value; InvalidateMeasure(); }
    }

    private Size Shown => new(_video.NaturalVideoWidth, _video.NaturalVideoHeight);

    /// <summary>Whether a player that reports <paramref name="shown"/> shows surplus pixels of a <paramref name="file"/> picture.</summary>
    internal static bool HasStripe(Size shown, Size file)
        => file.Width > 0 && file.Height > 0 && shown != file &&
           shown.Width - file.Width is >= 0 and < LargestBlock && shown.Height - file.Height is >= 0 and < LargestBlock;

    /// <summary>Where a picture of this shape lies in the slot: as large as fits, centred, like Stretch.Uniform.</summary>
    internal static Rect PictureIn(Size slot, Size file)
    {
        double scale = Math.Min(slot.Width / file.Width, slot.Height / file.Height);
        if (double.IsInfinity(scale)) scale = 1;   // a slot without limits
        double width = file.Width * scale, height = file.Height * scale;
        return new Rect(Math.Max(0, (slot.Width - width) / 2), Math.Max(0, (slot.Height - height) / 2), width, height);
    }

    private Size WithStripe(Size picture)
    {
        static double Whole(double length, double shown, double file) => shown > file ? length * shown / (file - Mixed) : length;
        return new Size(Whole(picture.Width, Shown.Width, _fileSize.Width), Whole(picture.Height, Shown.Height, _fileSize.Height));
    }

    protected override Size MeasureOverride(Size available)
    {
        bool stripe = HasStripe(Shown, _fileSize);
        _video.Stretch = stripe ? Stretch.Fill : Stretch.Uniform;
        if (!stripe) return base.MeasureOverride(available);
        var picture = PictureIn(available, _fileSize).Size;
        _video.Measure(WithStripe(picture));
        return picture;
    }

    protected override Size ArrangeOverride(Size slot)
    {
        if (!HasStripe(Shown, _fileSize))
        {
            _video.Clip = null;
            return base.ArrangeOverride(slot);
        }
        var picture = PictureIn(slot, _fileSize);
        _video.Clip = new RectangleGeometry(new Rect(picture.Size));
        _video.Arrange(new Rect(picture.Location, WithStripe(picture.Size)));
        return slot;
    }
}
