// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FluentFlyout.Classes.Utils;

/// <summary>
/// Shows album art in an <see cref="ImageBrush"/> at the exact pixel size its element is drawn at,
/// shrunk once with WIC's Fant filter (as Windows' own media controls do) instead of being scaled by WPF when drawn.
/// Follows the element's size and position and the window's DPI.
/// </summary>
internal sealed class FantCover
{
    private readonly FrameworkElement _frame;
    private readonly ImageBrush _brush;
    private readonly MatrixTransform _snap = new();
    private BitmapImage? _source;

    /// <param name="frame">The element whose bounds the brush fills. Its render transform is set to put it on whole pixels.</param>
    /// <param name="brush">The brush that shows the cover</param>
    public FantCover(FrameworkElement frame, ImageBrush brush)
    {
        _frame = frame;
        _brush = brush;
        _frame.RenderTransform = _snap;

        // hooked here, since Loaded comes after the frame's first layout pass, and a tree without a window never gets Loaded
        _frame.SizeChanged += Reapply;
        _frame.Loaded += (_, _) =>
        {
            // a change of size above the frame can move it too, since the taskbar widget scales its content to 0.9 around
            // its vertical middle. Loaded comes again after a theme change, so each handler is removed before it's added
            for (var element = VisualTreeHelper.GetParent(_frame); element != null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is FrameworkElement above)
                {
                    above.SizeChanged -= Reapply;
                    above.SizeChanged += Reapply;
                }
                if (element is Window window)
                {
                    window.DpiChanged -= Reapply;
                    window.DpiChanged += Reapply;
                }
            }
        };
    }

    /// <summary>
    /// The full-size thumbnail from <see cref="BitmapHelper.GetThumbnail"/>, or null for no cover
    /// </summary>
    public BitmapImage? Source
    {
        get => _source;
        set
        {
            _source = value;
            Apply();
            // and again after layout, since the caller can move the frame in the same update, as the taskbar widget does
            // when a cover replaces its music note
            SnapAfterLayout();
        }
    }

    /// <summary>
    /// Puts the frame on whole pixels again once layout has run, for a change that moves it without changing any size
    /// </summary>
    public void SnapAfterLayout() => _frame.Dispatcher.BeginInvoke(Apply, DispatcherPriority.Loaded);

    private void Reapply(object sender, RoutedEventArgs e) => Apply();

    private void Apply()
    {
        if (_source == null)
        {
            _brush.ImageSource = null;
            return;
        }

        // before layout there's no size yet, and GetCoverForSize gives null, so the whole thumbnail shows
        var (pixelWidth, pixelHeight) = SnapToPixels();
        _brush.ImageSource = BitmapHelper.GetCoverForSize(_source, pixelWidth, pixelHeight) ?? _source;
    }

    /// <summary>
    /// Moves and scales the frame by less than a pixel so it covers whole device pixels and the cover is drawn 1:1,
    /// and gives its size in pixels (0 by 0 before layout). Transforms above the frame (the taskbar widget scales its
    /// content to 0.9) can otherwise leave it across fractions of pixels, where WPF resamples the cover when it draws it.
    /// </summary>
    private (int Width, int Height) SnapToPixels()
    {
        Size size = _frame.RenderSize;
        if (size.Width <= 0 || size.Height <= 0 || VisualTreeHelper.GetParent(_frame) is not Visual parent)
            return default;

        Visual root = parent;
        while (VisualTreeHelper.GetParent(root) is Visual next)
            root = next;

        // where the frame is drawn, in device pixels, without its own render transform (which this sets)
        GeneralTransform parentToRoot = parent.TransformToAncestor(root);
        Vector offset = VisualTreeHelper.GetOffset(_frame);
        DpiScale dpi = VisualTreeHelper.GetDpi(_frame);
        Rect drawn = parentToRoot.TransformBounds(new Rect((Point)offset, size));
        drawn.Scale(dpi.DpiScaleX, dpi.DpiScaleY);

        int pixelWidth = (int)Math.Round(drawn.Width);
        int pixelHeight = (int)Math.Round(drawn.Height);

        // the nearest whole pixels, back in the parent's units
        var pixels = new Rect(
            Math.Round(drawn.X + (drawn.Width - pixelWidth) / 2),
            Math.Round(drawn.Y + (drawn.Height - pixelHeight) / 2),
            pixelWidth,
            pixelHeight);
        pixels.Scale(1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY);

        // changing the matrix of the transform already in place doesn't start another layout pass
        if (parentToRoot.Inverse?.TransformBounds(pixels) is Rect target)
            _snap.Matrix = new Matrix(target.Width / size.Width, 0, 0, target.Height / size.Height, target.X - offset.X, target.Y - offset.Y);
        return (pixelWidth, pixelHeight);
    }
}