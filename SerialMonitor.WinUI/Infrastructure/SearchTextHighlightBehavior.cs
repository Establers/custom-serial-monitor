using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

public static class SearchTextHighlightBehavior
{
    public static readonly DependencyProperty HitForegroundProperty = DependencyProperty.RegisterAttached(
        "HitForeground", typeof(Brush), typeof(SearchTextHighlightBehavior), new PropertyMetadata(null, OnSegmentsChanged));
    public static readonly DependencyProperty HitBackgroundProperty = DependencyProperty.RegisterAttached(
        "HitBackground", typeof(Brush), typeof(SearchTextHighlightBehavior), new PropertyMetadata(null, OnSegmentsChanged));

    public static Brush? GetHitForeground(DependencyObject element) => (Brush?)element.GetValue(HitForegroundProperty);
    public static void SetHitForeground(DependencyObject element, Brush? brush) => element.SetValue(HitForegroundProperty, brush);
    public static Brush? GetHitBackground(DependencyObject element) => (Brush?)element.GetValue(HitBackgroundProperty);
    public static void SetHitBackground(DependencyObject element, Brush? brush) => element.SetValue(HitBackgroundProperty, brush);

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.RegisterAttached(
        "Segments",
        typeof(object),
        typeof(SearchTextHighlightBehavior),
        new PropertyMetadata(null, OnSegmentsChanged));

    public static object? GetSegments(DependencyObject element) =>
        element.GetValue(SegmentsProperty);

    public static void SetSegments(DependencyObject element, object? value) =>
        element.SetValue(SegmentsProperty, value);

    private static void OnSegmentsChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not TextBlock textBlock)
        {
            return;
        }

        textBlock.TextHighlighters.Clear();
        if (GetSegments(textBlock) is not IEnumerable<EventTextSegment> segments ||
            GetHitForeground(textBlock) is not { } foreground || GetHitBackground(textBlock) is not { } background)
        {
            return;
        }

        var highlighter = new TextHighlighter
        {
            Foreground = foreground,
            Background = background
        };
        var textOffset = 0;
        foreach (var segment in segments)
        {
            if (segment.IsMatch && segment.Text.Length > 0)
            {
                highlighter.Ranges.Add(new TextRange
                {
                    StartIndex = textOffset,
                    Length = segment.Text.Length
                });
            }

            textOffset += segment.Text.Length;
        }

        if (highlighter.Ranges.Count > 0)
        {
            textBlock.TextHighlighters.Add(highlighter);
        }
    }
}
