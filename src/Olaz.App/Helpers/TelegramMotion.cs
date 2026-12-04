using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Olaz.App.Helpers;

/// <summary>
/// GPU-accelerated <see cref="Microsoft.UI.Composition"/> motion primitives tuned to
/// Telegram Desktop's crisp, snappy spring-out feel (60/120Hz native compositor thread).
/// </summary>
public static class TelegramMotion
{
    private static CubicBezierEasingFunction EaseOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

    private static CubicBezierEasingFunction EaseInOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.40f, 0.0f), new Vector2(0.20f, 1.0f));

    /// <summary>
    /// Smooth Telegram-style subtle slide + fade entrance (100% GPU compositor, zero layout thrash).
    /// </summary>
    public static void FadeSlideIn(UIElement element, float offsetX = 0f, float offsetY = 10f, int durationMs = 175)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var ease = EaseOut(c);
            var dur = TimeSpan.FromMilliseconds(durationMs);

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, ease);
            opacity.Duration = dur;

            var trans = c.CreateVector3KeyFrameAnimation();
            trans.InsertKeyFrame(0f, new Vector3(offsetX, offsetY, 0f));
            trans.InsertKeyFrame(1f, Vector3.Zero, ease);
            trans.Duration = dur;

            visual.StartAnimation("Opacity", opacity);
            visual.StartAnimation("Translation", trans);
        }
        catch { }
    }

    /// <summary>
    /// Smooth GPU opacity tween for hover pills &amp; indicators.
    /// </summary>
    public static void FadeTo(UIElement element, float targetOpacity, int durationMs = 110)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var anim = c.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1f, targetOpacity, EaseInOut(c));
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Opacity", anim);
        }
        catch
        {
            element.Opacity = targetOpacity;
        }
    }

    /// <summary>
    /// Snappy spring-pop appearance for floating buttons (Scroll-to-Bottom FAB, badges).
    /// </summary>
    public static void PopShow(UIElement element, int durationMs = 165)
    {
        try
        {
            element.Visibility = Visibility.Visible;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var ease = EaseOut(c);
            var dur = TimeSpan.FromMilliseconds(durationMs);

            visual.CenterPoint = new Vector3((float)(element.ActualSize.X * 0.5f), (float)(element.ActualSize.Y * 0.5f), 0f);
            if (visual.CenterPoint == Vector3.Zero) visual.CenterPoint = new Vector3(20f, 20f, 0f);

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.76f, 0.76f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, ease);
            scale.Duration = dur;

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, ease);
            opacity.Duration = dur;

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
        }
        catch
        {
            element.Visibility = Visibility.Visible;
            element.Opacity = 1;
        }
    }

    /// <summary>
    /// Smooth GPU shrink + fade hide for floating buttons.
    /// </summary>
    public static void PopHide(UIElement element, int durationMs = 120)
    {
        if (element.Visibility != Visibility.Visible) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            var dur = TimeSpan.FromMilliseconds(durationMs);

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1f, new Vector3(0.78f, 0.78f, 1f), EaseInOut(c));
            scale.Duration = dur;

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 0f, EaseInOut(c));
            opacity.Duration = dur;

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (visual.Opacity < 0.05f)
                    element.Visibility = Visibility.Collapsed;
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Smooth Telegram drawer slide-in from right edge.
    /// </summary>
    public static void SlideInFromRight(UIElement element, float distance = 32f, int durationMs = 190) =>
        FadeSlideIn(element, offsetX: distance, offsetY: 0f, durationMs: durationMs);

    /// <summary>
    /// Enables implicit GPU Offset animation so moving elements glide smoothly instead of jumping.
    /// </summary>
    public static void EnableImplicitOffset(UIElement element, int durationMs = 170)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var offsetAnim = c.CreateVector3KeyFrameAnimation();
            offsetAnim.Target = "Offset";
            offsetAnim.InsertExpressionKeyFrame(1.0f, "this.FinalValue", EaseOut(c));
            offsetAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            var implicitAnims = visual.ImplicitAnimations ?? c.CreateImplicitAnimationCollection();
            implicitAnims["Offset"] = offsetAnim;
            visual.ImplicitAnimations = implicitAnims;
        }
        catch { }
    }

    /// <summary>
    /// Subtle tactile scale feedback on press (like Telegram send &amp; folder buttons).
    /// </summary>
    public static void PulseTap(UIElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.CenterPoint = new Vector3((float)(element.ActualSize.X * 0.5f), (float)(element.ActualSize.Y * 0.5f), 0f);
            var anim = c.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(0f, Vector3.One);
            anim.InsertKeyFrame(0.4f, new Vector3(0.90f, 0.90f, 1f), EaseInOut(c));
            anim.InsertKeyFrame(1f, Vector3.One, EaseOut(c));
            anim.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Scale", anim);
        }
        catch { }
    }
}
