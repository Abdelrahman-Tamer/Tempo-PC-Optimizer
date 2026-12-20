using System.Windows;

namespace Tempo.Controls
{
    /// <summary>
    /// Attached state flags for TempoPrimaryButton inline progress and completion states.
    /// </summary>
    public static class ButtonProgress
    {
        public static readonly DependencyProperty IsRunningProperty =
            DependencyProperty.RegisterAttached(
                "IsRunning",
                typeof(bool),
                typeof(ButtonProgress),
                new PropertyMetadata(false));

        public static bool GetIsRunning(DependencyObject obj) => (bool)obj.GetValue(IsRunningProperty);
        public static void SetIsRunning(DependencyObject obj, bool value) => obj.SetValue(IsRunningProperty, value);

        public static readonly DependencyProperty IsSuccessProperty =
            DependencyProperty.RegisterAttached(
                "IsSuccess",
                typeof(bool),
                typeof(ButtonProgress),
                new PropertyMetadata(false));

        public static bool GetIsSuccess(DependencyObject obj) => (bool)obj.GetValue(IsSuccessProperty);
        public static void SetIsSuccess(DependencyObject obj, bool value) => obj.SetValue(IsSuccessProperty, value);
    }
}
