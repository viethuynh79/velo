using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Olaz.App.Helpers;

/// <summary>
/// GPU-compositor motion engine combining:
/// - <c>wellyshen/use-web-animations</c> lifecycle &amp; cancellation tokens (eliminating overlapping show/hide races),
/// - <c>Huzaifa-Khan-Official/Animated-Website</c> GSAP-inspired physics springs, easing curves &amp; stagger choreography,
/// - <c>stesel/react-frame-rate</c> adaptive motion scaling &amp; OS reduced-motion respect.
/// Every animation runs 100% on the native <see cref="Compositor"/> thread (zero layout thrash).
/// </summary>
public static class TelegramMotion
{
    private sealed class MotionSlot
    {
        public int Generation;
        public bool ImplicitOffsetEnabled;
    }

    private static readonly ConditionalWeakTable<UIElement, MotionSlot> Slots = new();

    private static int NextGeneration(UIElement element)
    {
        var slot = Slots.GetOrCreateValue(element);
        return ++slot.Generation;
    }

    private static bool IsCurrentGeneration(UIElement element, int gen) =>
        Slots.TryGetValue(element, out var slot) && slot.Generation == gen;

    // ---- GSAP & Telegram Easing Curves ----
    private static CubicBezierEasingFunction Power3Out(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

    private static CubicBezierEasingFunction ExpoOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.19f, 1.0f), new Vector2(0.22f, 1.0f));

    private static CubicBezierEasingFunction BackOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.34f, 1.42f), new Vector2(0.64f, 1.0f));

    private static CubicBezierEasingFunction EaseInOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.40f, 0.0f), new Vector2(0.20f, 1.0f));

    private static Vector3 CenterOf(UIElement element, float fallback = 20f)
    {
        var sz = element.ActualSize;
        return sz.X > 1f && sz.Y > 1f
            ? new Vector3(sz.X * 0.5f, sz.Y * 0.5f, 0f)
            : new Vector3(fallback, fallback, 0f);
    }

    /// <summary>
    /// Smooth Telegram / GSAP-style slide + fade (+ optional scale) entrance on the GPU compositor.
    /// Supports GPU-side <paramref name="delayMs"/> for stagger timelines without C# timers.
    /// </summary>
    public static void FadeSlideIn(
        UIElement element,
        float offsetX = 0f,
        float offsetY = 10f,
        int durationMs = 175,
        int delayMs = 0,
        float scaleFrom = 1.0f)
    {
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        NextGeneration(element);
        if (durMs <= 0)
        {
            ResetVisual(element, visible: true);
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var ease = Power3Out(c);
            var dur = TimeSpan.FromMilliseconds(durMs);
            var delay = delayMs > 0 ? TimeSpan.FromMilliseconds(FrameRateBudget.ScaleDuration(delayMs)) : TimeSpan.Zero;

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, ease);
            opacity.Duration = dur;
            if (delay > TimeSpan.Zero)
            {
                visual.Opacity = 0f;
                opacity.DelayTime = delay;
                opacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            }

            var trans = c.CreateVector3KeyFrameAnimation();
            trans.InsertKeyFrame(0f, new Vector3(offsetX, offsetY, 0f));
            trans.InsertKeyFrame(1f, Vector3.Zero, ease);
            trans.Duration = dur;
            if (delay > TimeSpan.Zero)
            {
                trans.DelayTime = delay;
                trans.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            }

            visual.StartAnimation("Opacity", opacity);
            visual.StartAnimation("Translation", trans);

            if (Math.Abs(scaleFrom - 1.0f) > 0.001f)
            {
                visual.StopAnimation("Scale");
                visual.CenterPoint = CenterOf(element, 36f);
                var scale = c.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(0f, new Vector3(scaleFrom, scaleFrom, 1f));
                scale.InsertKeyFrame(1f, Vector3.One, ease);
                scale.Duration = dur;
                if (delay > TimeSpan.Zero)
                {
                    scale.DelayTime = delay;
                    scale.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
                visual.StartAnimation("Scale", scale);
            }
        }
        catch { }
    }

    /// <summary>
    /// GSAP-inspired GPU stagger entrance across visible sibling items (zero timers, capped count).
    /// </summary>
    public static void StaggerFadeSlideIn(
        IEnumerable<UIElement> elements,
        float offsetX = 0f,
        float offsetY = 10f,
        int durationMs = 170,
        int staggerMs = 20,
        int maxStaggerCount = 8)
    {
        if (!FrameRateBudget.EnableStagger)
        {
            foreach (var el in elements) ResetVisual(el, visible: true);
            return;
        }

        var idx = 0;
        foreach (var el in elements)
        {
            if (idx < maxStaggerCount)
                FadeSlideIn(el, offsetX, offsetY, durationMs, delayMs: idx * staggerMs);
            else
                ResetVisual(el, visible: true);
            idx++;
        }
    }

    /// <summary>
    /// Authentic directional Telegram message bubble pop-in (slides subtly from sender side + micro-scale).
    /// </summary>
    public static void BubblePopIn(UIElement element, bool isMine)
    {
        FadeSlideIn(
            element,
            offsetX: isMine ? 14f : -14f,
            offsetY: 9f,
            durationMs: 185,
            scaleFrom: 0.95f);
    }

    /// <summary>
    /// Smooth WAAPI-style fade + slight shrink exit before removing a deleted message bubble.
    /// </summary>
    public static void CollapseOut(UIElement element, Action? onCompleted = null, int durationMs = 150)
    {
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        var gen = NextGeneration(element);
        if (durMs <= 0)
        {
            onCompleted?.Invoke();
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            var dur = TimeSpan.FromMilliseconds(durMs);
            var ease = EaseInOut(c);

            visual.CenterPoint = CenterOf(element, 40f);

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1f, new Vector3(0.90f, 0.90f, 1f), ease);
            scale.Duration = dur;

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 0f, ease);
            opacity.Duration = dur;

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (IsCurrentGeneration(element, gen))
                    onCompleted?.Invoke();
            };
        }
        catch
        {
            onCompleted?.Invoke();
        }
    }

    /// <summary>
    /// Smooth GPU opacity tween for hover pills &amp; indicators (auto-cancels overlapping fades).
    /// </summary>
    public static void FadeTo(UIElement element, float targetOpacity, int durationMs = 105)
    {
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        NextGeneration(element);
        if (durMs <= 0)
        {
            try { ElementCompositionPreview.GetElementVisual(element).Opacity = targetOpacity; } catch { }
            element.Opacity = targetOpacity;
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.StopAnimation("Opacity");
            var anim = c.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1f, targetOpacity, EaseInOut(c));
            anim.Duration = TimeSpan.FromMilliseconds(durMs);
            visual.StartAnimation("Opacity", anim);
        }
        catch
        {
            element.Opacity = targetOpacity;
        }
    }

    /// <summary>
    /// Snappy spring-pop appearance for floating controls (Scroll-to-Bottom FAB, DeleteUndoBar, badges).
    /// Generation-token guarded against rapid show/hide races.
    /// </summary>
    public static void PopShow(UIElement element, int durationMs = 175)
    {
        NextGeneration(element);
        element.Visibility = Visibility.Visible;
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        if (durMs <= 0)
        {
            ResetVisual(element, visible: true);
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = CenterOf(element, 20f);

            var scale = c.CreateSpringVector3Animation();
            scale.InitialValue = new Vector3(0.74f, 0.74f, 1f);
            scale.FinalValue = Vector3.One;
            scale.DampingRatio = 0.68f;
            scale.Period = TimeSpan.FromMilliseconds(Math.Max(32, durMs / 3.4));

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, Power3Out(c));
            opacity.Duration = TimeSpan.FromMilliseconds(durMs);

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
    /// Smooth GPU shrink + fade hide for floating buttons (race-safe: cancels cleanly if PopShow runs).
    /// </summary>
    public static void PopHide(UIElement element, int durationMs = 120)
    {
        if (element.Visibility != Visibility.Visible) return;
        var gen = NextGeneration(element);
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        if (durMs <= 0)
        {
            element.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = CenterOf(element, 20f);

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            var dur = TimeSpan.FromMilliseconds(durMs);
            var ease = EaseInOut(c);

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1f, new Vector3(0.78f, 0.78f, 1f), ease);
            scale.Duration = dur;

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 0f, ease);
            opacity.Duration = dur;

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (IsCurrentGeneration(element, gen))
                    element.Visibility = Visibility.Collapsed;
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Smooth Telegram drawer slide-in from right edge (ExpoOut curve).</summary>
    public static void SlideInFromRight(UIElement element, float distance = 36f, int durationMs = 200)
    {
        element.Visibility = Visibility.Visible;
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        NextGeneration(element);
        if (durMs <= 0)
        {
            ResetVisual(element, visible: true);
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var ease = ExpoOut(c);
            var dur = TimeSpan.FromMilliseconds(durMs);

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, ease);
            opacity.Duration = dur;

            var trans = c.CreateVector3KeyFrameAnimation();
            trans.InsertKeyFrame(0f, new Vector3(distance, 0f, 0f));
            trans.InsertKeyFrame(1f, Vector3.Zero, ease);
            trans.Duration = dur;

            visual.StartAnimation("Opacity", opacity);
            visual.StartAnimation("Translation", trans);
        }
        catch { }
    }

    /// <summary>Smooth Telegram drawer slide-out to right edge before collapsing.</summary>
    public static void SlideOutToRight(UIElement element, Action? onCompleted = null, float distance = 28f, int durationMs = 140)
    {
        if (element.Visibility != Visibility.Visible)
        {
            onCompleted?.Invoke();
            return;
        }
        var gen = NextGeneration(element);
        var durMs = FrameRateBudget.ScaleDuration(durationMs);
        if (durMs <= 0)
        {
            element.Visibility = Visibility.Collapsed;
            onCompleted?.Invoke();
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            var dur = TimeSpan.FromMilliseconds(durMs);
            var ease = EaseInOut(c);

            var opacity = c.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 0f, ease);
            opacity.Duration = dur;

            var trans = c.CreateVector3KeyFrameAnimation();
            trans.InsertKeyFrame(1f, new Vector3(distance, 0f, 0f), ease);
            trans.Duration = dur;

            visual.StartAnimation("Opacity", opacity);
            visual.StartAnimation("Translation", trans);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (IsCurrentGeneration(element, gen))
                {
                    element.Visibility = Visibility.Collapsed;
                    ResetVisual(element, visible: false);
                    onCompleted?.Invoke();
                }
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
            onCompleted?.Invoke();
        }
    }

    /// <summary>
    /// Enables implicit GPU Offset animation so moving elements (like pinned rows reordering)
    /// glide smoothly instead of teleporting. Idempotent per element.
    /// </summary>
    public static void EnableImplicitOffset(UIElement element, int durationMs = 190)
    {
        var slot = Slots.GetOrCreateValue(element);
        if (!FrameRateBudget.AnimationsAllowed)
        {
            if (slot.ImplicitOffsetEnabled)
            {
                try { ElementCompositionPreview.GetElementVisual(element).ImplicitAnimations = null; } catch { }
                slot.ImplicitOffsetEnabled = false;
            }
            return;
        }
        if (slot.ImplicitOffsetEnabled) return;

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            var offsetAnim = c.CreateVector3KeyFrameAnimation();
            offsetAnim.Target = "Offset";
            offsetAnim.InsertExpressionKeyFrame(1.0f, "this.FinalValue", Power3Out(c));
            offsetAnim.Duration = TimeSpan.FromMilliseconds(FrameRateBudget.ScaleDuration(durationMs));

            var implicitAnims = visual.ImplicitAnimations ?? c.CreateImplicitAnimationCollection();
            implicitAnims["Offset"] = offsetAnim;
            visual.ImplicitAnimations = implicitAnims;
            slot.ImplicitOffsetEnabled = true;
        }
        catch { }
    }

    /// <summary>Tactile spring press micro-interaction on buttons, reaction chips &amp; rail tiles.</summary>
    public static void PulseTap(UIElement element, float dipScale = 0.90f)
    {
        if (!FrameRateBudget.EnableMicroInteractions) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.CenterPoint = CenterOf(element, 18f);
            var anim = c.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(0f, Vector3.One);
            anim.InsertKeyFrame(0.36f, new Vector3(dipScale, dipScale, 1f), EaseInOut(c));
            anim.InsertKeyFrame(1f, Vector3.One, BackOut(c));
            anim.Duration = TimeSpan.FromMilliseconds(FrameRateBudget.ScaleDuration(185));
            visual.StartAnimation("Scale", anim);
        }
        catch { }
    }

    /// <summary>Subtle tactile press-down scale for list rows &amp; cards.</summary>
    public static void PressScale(UIElement element, bool pressed, float pressedScale = 0.985f)
    {
        if (!FrameRateBudget.EnableMicroInteractions) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var c = visual.Compositor;
            visual.CenterPoint = CenterOf(element, 30f);
            var anim = c.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(1f, pressed ? new Vector3(pressedScale, pressedScale, 1f) : Vector3.One, Power3Out(c));
            anim.Duration = TimeSpan.FromMilliseconds(pressed ? 75 : 130);
            visual.StartAnimation("Scale", anim);
        }
        catch { }
    }

    private static void ResetVisual(UIElement element, bool visible)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Opacity = visible ? 1f : 0f;
            visual.Scale = Vector3.One;
            if (visible) element.Opacity = 1.0;
        }
        catch { }
    }
}
