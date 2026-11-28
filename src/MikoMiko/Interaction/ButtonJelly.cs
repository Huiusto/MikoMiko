using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseEventHandler = System.Windows.Input.MouseEventHandler;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace MikoMiko.Interaction
{
    /// <summary>
    /// 全局按钮果冻动效：按下横向铺开、纵向压缩，松开时反向挤压并弹性回弹。
    /// 通过类级路由事件覆盖 Button / ToggleButton / RepeatButton 等 ButtonBase。
    /// </summary>
    internal static class ButtonJelly
    {
        private static bool _installed;
        private static readonly Duration PressDuration = new Duration(TimeSpan.FromMilliseconds(80));
        private static readonly Duration ReleaseDuration = new Duration(TimeSpan.FromMilliseconds(480));

        public static void Install()
        {
            if (_installed) return;
            _installed = true;

            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(OnMouseDown));
            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler(OnMouseUp));
            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.MouseEnterEvent,
                new MouseEventHandler(OnMouseEnter));
            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.MouseLeaveEvent,
                new MouseEventHandler(OnMouseLeave));
            EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent,
                new RoutedEventHandler(OnClick));
        }

        private static ScaleTransform? EnsureScale(ButtonBase button)
        {
            if (button.RenderTransform is ScaleTransform scale) return scale;

            // 已经使用其它变换的按钮不强行覆盖，避免影响页面原有动画。
            if (button.RenderTransform is not null && button.RenderTransform is not TransformGroup) return null;

            scale = new ScaleTransform(1, 1);
            button.RenderTransform = scale;
            button.RenderTransformOrigin = new Point(0.5, 0.5);
            return scale;
        }

        private static void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ButtonBase button || !button.IsEnabled) return;
            var scale = EnsureScale(button);
            if (scale is null) return;

            // 按下时像果冻一样横向略微铺开、纵向压缩。
            Animate(scale, 1.06, 0.90, PressDuration, new QuadraticEase { EasingMode = EasingMode.EaseOut });
        }

        private static void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ButtonBase button || !button.IsEnabled) return;
            Jelly(button);
        }

        private static void OnClick(object sender, RoutedEventArgs e)
        {
            // 键盘（空格/回车）触发时没有 MouseUp，用 Click 兜底回弹。
            if (sender is ButtonBase button && Mouse.LeftButton != MouseButtonState.Pressed)
                Jelly(button);
        }

        private static void OnMouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is not ButtonBase button || !button.IsEnabled) return;
            if (Mouse.LeftButton == MouseButtonState.Pressed) return;
            var scale = EnsureScale(button);
            if (scale is null) return;
            Animate(scale, 1.025, 1.025, new Duration(TimeSpan.FromMilliseconds(180)),
                new QuadraticEase { EasingMode = EasingMode.EaseOut });
        }

        private static void OnMouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is not ButtonBase button || !button.IsEnabled) return;
            if (Mouse.LeftButton == MouseButtonState.Pressed) return;
            Jelly(button);
        }

        private static void Jelly(ButtonBase button)
        {
            var scale = EnsureScale(button);
            if (scale is null) return;

            // 非对称挤压：先横向收紧、纵向拉长，再逐渐回到原尺寸，形成苹果式的软弹感。
            var ease = new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 2, Springiness = 4.2 };

            var x = new DoubleAnimationUsingKeyFrames { Duration = ReleaseDuration };
            x.KeyFrames.Add(new EasingDoubleKeyFrame(0.94, KeyTime.FromPercent(0.18), ease));
            x.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromPercent(0.42), ease));
            x.KeyFrames.Add(new EasingDoubleKeyFrame(0.98, KeyTime.FromPercent(0.68), ease));
            x.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), ease));

            var y = new DoubleAnimationUsingKeyFrames { Duration = ReleaseDuration };
            y.KeyFrames.Add(new EasingDoubleKeyFrame(1.07, KeyTime.FromPercent(0.18), ease));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromPercent(0.42), ease));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(1.02, KeyTime.FromPercent(0.68), ease));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), ease));

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, x, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, y, HandoffBehavior.SnapshotAndReplace);
        }

        private static void Animate(ScaleTransform scale, double value, double valueY, Duration duration, IEasingFunction easing)
        {
            var x = new DoubleAnimation(value, duration) { EasingFunction = easing, FillBehavior = FillBehavior.HoldEnd };
            var y = new DoubleAnimation(valueY, duration) { EasingFunction = easing, FillBehavior = FillBehavior.HoldEnd };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, x, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, y, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
