using System;
using System.Collections.Generic;

namespace StickyHomeworks.Services;

/// <summary>
/// 窗口矩形（单位：DIP）。
/// </summary>
public readonly record struct AutoFitRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;

    public double Bottom => Top + Height;

    public double CenterX => Left + Width / 2d;

    public double CenterY => Top + Height / 2d;

    public bool Contains(double x, double y)
        => x >= Left && x <= Right && y >= Top && y <= Bottom;

    public bool ApproximatelyEquals(AutoFitRect other, double tolerance = AutoFitCalculator.Tolerance)
        => Math.Abs(Left - other.Left) <= tolerance
           && Math.Abs(Top - other.Top) <= tolerance
           && Math.Abs(Width - other.Width) <= tolerance
           && Math.Abs(Height - other.Height) <= tolerance;
}

/// <summary>
/// 一次自动适配计算的输入。
/// </summary>
/// <param name="Baseline">用户基准窗口矩形（不含自动扩宽产生的临时偏移）。</param>
/// <param name="WorkArea">目标显示器工作区。</param>
/// <param name="ColumnStep">加宽一列对应的窗口宽度增量。</param>
/// <param name="MaxWidthRatio">最大宽度占工作区宽度的比例。</param>
/// <param name="HorizontalChrome">窗口横向固定开销（DIP，例如边框和左右边距）；提供后会按真实整列门槛补充候选宽度。</param>
public sealed record AutoFitRequest(
    AutoFitRect Baseline,
    AutoFitRect WorkArea,
    double ColumnStep,
    double MaxWidthRatio = AutoFitCalculator.DefaultMaxWidthRatio,
    double HorizontalChrome = 0d);

/// <summary>
/// 一次自动适配计算的结果。
/// </summary>
/// <param name="Window">应当应用的窗口矩形。</param>
/// <param name="NeedsVerticalScroll">加到最大宽度仍放不下，需要纵向滚动兜底。</param>
/// <param name="IsRestored">目标宽度等于基准宽度（无需扩宽 / 已复原）。</param>
/// <param name="WasClamped">基准矩形曾被夹回工作区。</param>
public sealed record AutoFitResult(
    AutoFitRect Window,
    bool NeedsVerticalScroll,
    bool IsRestored,
    bool WasClamped);

/// <summary>
/// 自动适配的纯计算部分：与 WPF 解耦，便于单元测试。
/// </summary>
public static class AutoFitCalculator
{
    /// <summary>最大宽度占工作区宽度的默认比例。</summary>
    public const double DefaultMaxWidthRatio = 0.7;

    /// <summary>比较窗口矩形时使用的容差（DIP）。</summary>
    public const double Tolerance = 0.5;

    private const int MaxCandidates = 512;

    /// <summary>
    /// 选出窗口所在的显示器工作区：优先取包含窗口中心的那个，否则取最近的一个。
    /// </summary>
    public static AutoFitRect SelectWorkArea(AutoFitRect window, IReadOnlyList<AutoFitRect>? workAreas, AutoFitRect fallback)
    {
        if (workAreas == null || workAreas.Count == 0)
            return fallback;

        var cx = window.CenterX;
        var cy = window.CenterY;

        foreach (var area in workAreas)
        {
            if (area.Contains(cx, cy))
                return area;
        }

        var best = workAreas[0];
        var bestDistance = double.MaxValue;
        foreach (var area in workAreas)
        {
            var distance = DistanceToArea(area, cx, cy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = area;
            }
        }

        return best;
    }

    private static double DistanceToArea(AutoFitRect area, double x, double y)
    {
        var dx = x < area.Left ? area.Left - x : (x > area.Right ? x - area.Right : 0d);
        var dy = y < area.Top ? area.Top - y : (y > area.Bottom ? y - area.Bottom : 0d);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// 窗口是否锚定右边缘（离工作区右边缘更近）。锚定的一侧在扩宽时保持不动。
    /// </summary>
    public static bool IsAnchoredRight(AutoFitRect window, AutoFitRect workArea)
        => (workArea.Right - window.Right) <= (window.Left - workArea.Left);

    /// <summary>
    /// 把窗口矩形夹回工作区（位置与尺寸都会被限制）。
    /// </summary>
    public static AutoFitRect ClampToWorkArea(AutoFitRect rect, AutoFitRect workArea)
    {
        var areaWidth = Math.Max(workArea.Width, 0d);
        var areaHeight = Math.Max(workArea.Height, 0d);
        var width = Math.Min(Math.Max(rect.Width, 0d), areaWidth);
        var height = Math.Min(Math.Max(rect.Height, 0d), areaHeight);
        var left = Math.Min(Math.Max(rect.Left, workArea.Left), workArea.Left + areaWidth - width);
        var top = Math.Min(Math.Max(rect.Top, workArea.Top), workArea.Top + areaHeight - height);
        return new AutoFitRect(left, top, width, height);
    }

    /// <summary>
    /// 自动扩宽的宽度上限：工作区宽度乘以比例，但绝不低于基准宽度。
    /// </summary>
    public static double GetMaxWidth(AutoFitRect baseline, AutoFitRect workArea, double ratio)
    {
        var areaWidth = Math.Max(workArea.Width, 0d);
        var normalized = ratio <= 0d || double.IsNaN(ratio) ? 1d : Math.Min(ratio, 1d);
        var cap = Math.Min(areaWidth, areaWidth * normalized);
        return Math.Max(baseline.Width, cap);
    }

    /// <summary>
    /// 候选宽度序列：从基准宽度开始按一列的步长递增，最后一个候选是上限宽度。
    /// </summary>
    public static IReadOnlyList<double> EnumerateCandidateWidths(double baselineWidth, double maxWidth, double step)
        => EnumerateCandidateWidths(baselineWidth, maxWidth, step, 0d);

    /// <summary>
    /// 候选宽度序列：在原有「基准宽度 + k 列」之外，再加上按窗口实际宽度对齐的整列门槛
    /// （<c>horizontalChrome + k × step</c>）。
    /// <para>
    /// 只用「基准 + 一列」会跳过真实门槛：例如基准 489.5、列宽 490、窗口横向开销 16 时，
    /// 489.5 + 490 = 979.5 仍差 16 才够两列，会被误判为放不下而直接跳到 70% 上限（1344）；
    /// 实际上 16 + 2×490 = 996 就放得下了。补上对齐到整列门槛的候选后，取到的是最小可行宽度。
    /// </para>
    /// </summary>
    public static IReadOnlyList<double> EnumerateCandidateWidths(
        double baselineWidth, double maxWidth, double step, double horizontalChrome)
    {
        var candidates = new List<double>();
        if (maxWidth <= baselineWidth + Tolerance)
        {
            candidates.Add(baselineWidth);
            return candidates;
        }

        var stepValue = step > Tolerance
            ? step
            : Math.Max(Tolerance, (maxWidth - baselineWidth) / 8d);

        candidates.Add(baselineWidth);
        var current = baselineWidth + stepValue;
        var guard = 0;
        while (current < maxWidth - Tolerance && guard++ < MaxCandidates)
        {
            candidates.Add(current);
            current += stepValue;
        }

        if (horizontalChrome > 0d && step > Tolerance)
        {
            // 留 0.5 DIP 的取整余量：SetWindowPos 按设备像素取整，恰好压在门槛上可能差半个像素又掉回少一列。
            var boundary = horizontalChrome + stepValue + 0.5d;
            guard = 0;
            while (boundary < maxWidth - Tolerance && guard++ < MaxCandidates)
            {
                if (boundary > baselineWidth + Tolerance)
                    candidates.Add(boundary);
                boundary += stepValue;
            }
        }

        candidates.Add(maxWidth);
        candidates.Sort();
        var distinct = new List<double>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (distinct.Count == 0 || candidate - distinct[^1] > Tolerance)
                distinct.Add(candidate);
        }

        return distinct;
    }
    /// <summary>
    /// 计算目标窗口矩形：找能放下全部内容的最小宽度，锚定边不动；找不到时取上限并要求纵向滚动兜底。
    /// </summary>
    /// <param name="request">计算输入。</param>
    /// <param name="contentFits">给定窗口宽度时内容是否全部可见。</param>
    public static AutoFitResult Fit(AutoFitRequest request, Func<double, bool> contentFits)
    {
        ArgumentNullException.ThrowIfNull(contentFits);

        var workArea = request.WorkArea;
        var clamped = ClampToWorkArea(request.Baseline, workArea);
        var wasClamped = !clamped.ApproximatelyEquals(request.Baseline);
        var maxWidth = GetMaxWidth(clamped, workArea, request.MaxWidthRatio);

        var chosen = maxWidth;
        var fits = false;
        foreach (var candidate in EnumerateCandidateWidths(clamped.Width, maxWidth, request.ColumnStep, request.HorizontalChrome))
        {
            bool ok;
            try
            {
                ok = contentFits(candidate);
            }
            catch
            {
                // 测量失败时按「放不下」处理，最终走纵向滚动兜底，保证内容不会被裁掉。
                ok = false;
            }

            if (!ok)
                continue;

            chosen = candidate;
            fits = true;
            break;
        }

        var anchorRight = IsAnchoredRight(clamped, workArea);
        var left = anchorRight ? clamped.Right - chosen : clamped.Left;
        var target = ClampToWorkArea(new AutoFitRect(left, clamped.Top, chosen, clamped.Height), workArea);

        return new AutoFitResult(target, !fits, chosen <= clamped.Width + Tolerance, wasClamped);
    }
}

/// <summary>
/// 自动适配的状态机：记录用户基准、是否因手动调整而暂停，以及开关是否启用。
/// 纯逻辑，便于单元测试。
/// </summary>
public sealed class AutoFitState
{
    /// <summary>用户基准窗口矩形（已夹回工作区）。</summary>
    public AutoFitRect? Baseline { get; private set; }

    /// <summary>用户手动调整后暂停内容驱动的扩宽与复原。</summary>
    public bool IsPaused { get; private set; }

    /// <summary>重置基准（启动、展开切换、从设置恢复位置时调用）。</summary>
    public void ResetBaseline(AutoFitRect rect) => Baseline = rect;

    /// <summary>用户手动移动或缩放：当前矩形成为新基准，并暂停自动适配。</summary>
    public void NotifyManualAdjust(AutoFitRect current, AutoFitRect workArea)
    {
        Baseline = AutoFitCalculator.ClampToWorkArea(current, workArea);
        IsPaused = true;
    }

    /// <summary>内容或布局相关设置变化：恢复自动适配。</summary>
    public void NotifyContentChanged() => IsPaused = false;

    /// <summary>
    /// 结合当前状态给出应当应用的窗口矩形。
    /// </summary>
    public AutoFitResult Resolve(
        AutoFitRect workArea,
        bool enabled,
        double columnStep,
        double maxWidthRatio,
        Func<double, bool> contentFits,
        double horizontalChrome = 0d)
    {
        var baseline = Baseline ?? new AutoFitRect(workArea.Left, workArea.Top, 0d, 0d);
        var clamped = AutoFitCalculator.ClampToWorkArea(baseline, workArea);
        Baseline = clamped;

        if (!enabled || IsPaused)
            return new AutoFitResult(clamped, false, true, !clamped.ApproximatelyEquals(baseline));

        return AutoFitCalculator.Fit(
            new AutoFitRequest(baseline, workArea, columnStep, maxWidthRatio, horizontalChrome),
            contentFits);
    }
}