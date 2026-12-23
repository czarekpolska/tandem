using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Tandem;

/// <summary>
/// Suwaki: naciśnięcie w dowolnym miejscu paska od razu łapie kropkę, więc można ciągnąć dalej bez puszczania
/// (sam IsMoveToPointEnabled tylko przeskakuje do miejsca kliknięcia).
/// </summary>
internal static class SliderDrag
{
    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnDown));

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider { IsMoveToPointEnabled: true } slider
            || slider.Template?.FindName("PART_Track", slider) is not Track { Thumb: { IsMouseOver: false } thumb } track) return;
        var value = track.ValueFromPoint(e.GetPosition(track));
        if (double.IsNaN(value) || double.IsInfinity(value)) return;
        slider.SetCurrentValue(RangeBase.ValueProperty, Math.Clamp(value, slider.Minimum, slider.Maximum));
        slider.UpdateLayout(); // kropka musi już stać pod kursorem, zanim zacznie się przeciąganie
        thumb.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = thumb });
        e.Handled = true;
    }
}
