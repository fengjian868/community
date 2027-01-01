// InkeysStrokeWidthEstimator.cs
// Stroke width estimation (raw-input speed mapping with SmoothStep, exponential lag filter,
// dual time/spatial radius transition clamping, arc-length terminal tip taper with rest
// restore, capsule tangency projection, and per-device width mode resolution) ported and
// adapted from Inkeys (https://github.com/Alan-CRL/Inkeys):
//   - Inkeys/Drawing/Draw3/Draw3.StrokeGeometry.cpp (ApplyLiveTipTaper / StrokeWidthEstimator)
//   - Inkeys/Drawing/Draw3/Draw3.InkPrediction.cpp
// Copyright (c) 2023-2026 AlanCRL Studio. Licensed under GPL-3.0.

using System;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;

namespace Ink_Canvas.Helpers
{
    internal enum StrokeInputSourceKind
    {
        Mouse = 0,
        Touch = 1,
        Pen = 2
    }

    internal enum InkStrokeWidthMode
    {
        Fixed = 0,
        SimulatedPressure = 1,
        HardwarePressure = 2
    }

    /// <summary>
    /// 统一笔锋估算器（移植自 Inkeys Draw3）：
    /// <list type="bullet">
    /// <item><description><see cref="InkStrokeWidthMode.SimulatedPressure"/>：使用原始输入速度经 SmoothStep 映射到 0.8x~1.4x 基准笔宽，配合 60ms 指数低通与时间/空间双重限速；抬笔按弧长驱动收锋（快速抬笔保留细尾，抬笔前停笔则末段回弹为圆头）并做公切线投影。</description></item>
    /// <item><description><see cref="InkStrokeWidthMode.HardwarePressure"/>：保留设备真实硬件压感（0.25 + 1.5 * clamp(p, 0, 1) 与 WPF/GPU 着色器完全一致），叠加轻量时间/空间限速抑制 ADC 抖动；抬笔收锋按 Inkeys 半强度（0.5）叠加。</description></item>
    /// <item><description><see cref="InkStrokeWidthMode.Fixed"/>：固定基准粗细（PressureFactor = 0.5），无收锋。</description></item>
    /// </list>
    /// </summary>
    internal sealed class InkeysStrokeWidthEstimator
    {
        internal const float SimulatedMinScale = 0.8f;
        internal const float SimulatedMaxScale = 1.4f;
        internal const float ExpectedSpeedDipPerSec = 500.0f;
        internal const float SimulatedLagTauSeconds = 0.060f;
        internal const float MaxDiameterChangePerBaseDiameterPerSecond = 3.0f;
        internal const float HardwareMaxDiameterChangePerBaseDiameterPerSecond = 18.0f;
        internal const float MaxRadiusChangePerPixel = 0.35f;
        internal const float CapsuleTangencySlope = 0.95f;
        internal const double TerminalTipTaperDurationSeconds = 0.055;
        /// <summary>Inkeys ApplyLiveTipTaper 的最大收锋深度：tipScale = 1 - 0.7 * SmoothStep01(...)。</summary>
        internal const float MaxTipTaperDepth = 0.7f;
        /// <summary>Inkeys kHardwarePressureTaperStrength：硬件压感笔迹收锋按半强度叠加。</summary>
        internal const float HardwareTaperStrength = 0.5f;
        /// <summary>Inkeys kVisualStableRadiusEpsilonPx：半径变化小于该值视为视觉收敛，可跳过重绘。</summary>
        internal const float VisualStableRadiusEpsilonPx = 0.02f;

        private float _baseDiameter = 3.0f;
        private float _minDiameter = 2.4f;
        private float _maxDiameter = 4.2f;
        private float _expectedSpeed = ExpectedSpeedDipPerSec;
        private float _currentDiameter = 3.0f;

        private bool _hasSample;
        private bool _hasRawInput;
        private bool _allowTouchHardwareUpgrade;
        private float _lastInputSpeed = -1.0f;
        private Point _lastRawPoint;
        private double _lastRawTime;
        private Point _lastModeledPoint;
        private double _lastModeledTime;
        private long _lastMovementStopwatchTicks;

        private readonly System.Collections.Generic.List<double> _pointTimes = new();

        public InkStrokeWidthMode Mode { get; private set; } = InkStrokeWidthMode.Fixed;
        public float BaseDiameter => _baseDiameter;
        public float CurrentDiameter => _currentDiameter;

        /// <summary>
        /// 抬笔终态收锋已执行：笔画的 PressureFactor 已是最终形态（含收锋或停笔回弹），
        /// 湿墨尾部视觉不得再叠加收锋，避免提交前最后一帧出现双重收锋闪动。
        /// </summary>
        public bool TerminalTaperApplied { get; private set; }

        /// <summary>WPF / GPU 干墨迹着色器统一压感宽度公式：0.25 + 1.5 * clamp(p, 0, 1)。</summary>
        internal static float PressureFactorToScale(float pressureFactor)
        {
            if (!float.IsFinite(pressureFactor)) return 1.0f;
            return 0.25f + 1.5f * Math.Clamp(pressureFactor, 0.0f, 1.0f);
        }

        /// <summary>宽度倍率反算为 WPF PressureFactor，保证湿墨、GPU 干墨与 .uink 导出零跳变。</summary>
        internal static float ScaleToPressureFactor(float widthScale)
        {
            if (!float.IsFinite(widthScale)) return 0.5f;
            return Math.Clamp((widthScale - 0.25f) / 1.5f, 0.01f, 1.0f);
        }

        internal static bool HasRealPressureVariation(float rawPressure)
        {
            return float.IsFinite(rawPressure) && rawPressure > 0.0f && Math.Abs(rawPressure - 0.5f) > 0.02f;
        }

        internal static InkStrokeWidthMode ResolveMode(
            Settings settings,
            StrokeInputSourceKind source,
            float rawPressure,
            bool isHighlighter)
        {
            if (isHighlighter)
                return InkStrokeWidthMode.Fixed;

            var canvas = settings?.Canvas;
            if (canvas == null)
                return source == StrokeInputSourceKind.Pen && float.IsFinite(rawPressure) && rawPressure > 0.0f
                    ? InkStrokeWidthMode.HardwarePressure
                    : InkStrokeWidthMode.SimulatedPressure;

            if (canvas.DisablePressure)
                return InkStrokeWidthMode.Fixed;

            int pointerMode = canvas.PointerBrushTipMode;
            // 兼容未迁移的旧调用/单测直接设置 InkStyle == 2。
            if (pointerMode != 1 && canvas.InkStyle == 2)
                pointerMode = 1;

            InkStrokeWidthMode pointerFallback = pointerMode == 1
                ? InkStrokeWidthMode.Fixed
                : InkStrokeWidthMode.SimulatedPressure;

            if (source == StrokeInputSourceKind.Mouse)
                return pointerFallback;

            if (source == StrokeInputSourceKind.Touch)
            {
                if (HasRealPressureVariation(rawPressure))
                {
                    return canvas.PenPressureWidthMode switch
                    {
                        2 => InkStrokeWidthMode.Fixed,
                        1 => InkStrokeWidthMode.SimulatedPressure,
                        _ => InkStrokeWidthMode.HardwarePressure
                    };
                }
                return pointerFallback;
            }

            // Pen / Stylus
            return canvas.PenPressureWidthMode switch
            {
                2 => InkStrokeWidthMode.Fixed,
                1 => InkStrokeWidthMode.SimulatedPressure,
                _ => (float.IsFinite(rawPressure) && rawPressure >= 0.0f && rawPressure <= 1.0f)
                    ? InkStrokeWidthMode.HardwarePressure
                    : pointerFallback
            };
        }

        internal float Begin(
            Point point,
            float baseDiameter,
            double timeSeconds,
            InkStrokeWidthMode mode,
            float rawPressure,
            bool allowTouchHardwareUpgrade = false,
            float expectedSpeed = ExpectedSpeedDipPerSec)
        {
            _baseDiameter = Math.Max(0.35f, float.IsFinite(baseDiameter) ? baseDiameter : 3.0f);
            _minDiameter = _baseDiameter * SimulatedMinScale;
            _maxDiameter = _baseDiameter * SimulatedMaxScale;
            _expectedSpeed = Math.Max(1.0f, expectedSpeed);
            Mode = mode;
            _allowTouchHardwareUpgrade = allowTouchHardwareUpgrade && mode != InkStrokeWidthMode.Fixed;

            _hasSample = true;
            _hasRawInput = true;
            _lastInputSpeed = -1.0f;
            _lastRawPoint = point;
            _lastRawTime = timeSeconds;
            _lastModeledPoint = point;
            _lastModeledTime = timeSeconds;
            _lastMovementStopwatchTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _pointTimes.Clear();
            _pointTimes.Add(timeSeconds);

            if (mode == InkStrokeWidthMode.HardwarePressure && float.IsFinite(rawPressure) && rawPressure > 0.0f)
            {
                float safe = Math.Clamp(rawPressure, 0.0f, 1.0f);
                _currentDiameter = _baseDiameter * PressureFactorToScale(safe);
                return safe;
            }

            _currentDiameter = _baseDiameter;
            return 0.5f;
        }

        internal void ObserveRawInput(Point rawPoint, float rawPressure, double timeSeconds)
        {
            if (!_hasRawInput)
            {
                _hasRawInput = true;
                _lastRawPoint = rawPoint;
                _lastRawTime = timeSeconds;
                _lastInputSpeed = -1.0f;
                return;
            }

            if (_allowTouchHardwareUpgrade && HasRealPressureVariation(rawPressure))
            {
                Mode = InkStrokeWidthMode.HardwarePressure;
                _allowTouchHardwareUpgrade = false;
            }

            double dt = timeSeconds - _lastRawTime;
            if (dt > 1e-6)
            {
                double dist = Hypot(rawPoint.X - _lastRawPoint.X, rawPoint.Y - _lastRawPoint.Y);
                _lastInputSpeed = (float)(dist / dt);
                _lastMovementStopwatchTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            _lastRawPoint = rawPoint;
            _lastRawTime = timeSeconds;
        }

        internal float AppendModeledPoint(Point point, float rawPressure, double timeSeconds)
        {
            if (!_hasSample)
                return Begin(point, _baseDiameter, timeSeconds, Mode, rawPressure, _allowTouchHardwareUpgrade, _expectedSpeed);

            double deltaTime = Math.Max(0.0, timeSeconds - _lastModeledTime);
            float pointDistance = (float)Hypot(point.X - _lastModeledPoint.X, point.Y - _lastModeledPoint.Y);

            float outPressure;
            switch (Mode)
            {
                case InkStrokeWidthMode.Fixed:
                    _currentDiameter = _baseDiameter;
                    outPressure = 0.5f;
                    break;

                case InkStrokeWidthMode.HardwarePressure:
                    if (float.IsFinite(rawPressure) && rawPressure > 0.0f)
                    {
                        float clamped = Math.Clamp(rawPressure, 0.0f, 1.0f);
                        float targetDiameter = _baseDiameter * PressureFactorToScale(clamped);
                        bool useTimeClamp = deltaTime >= 0.0005;
                        _currentDiameter = 2.0f * ClampRadiusTransition(
                            _currentDiameter * 0.5f,
                            targetDiameter * 0.5f,
                            _baseDiameter,
                            pointDistance,
                            deltaTime,
                            HardwareMaxDiameterChangePerBaseDiameterPerSecond,
                            useTimeClamp);
                        outPressure = ScaleToPressureFactor(_currentDiameter / _baseDiameter);
                    }
                    else
                    {
                        outPressure = ScaleToPressureFactor(_currentDiameter / _baseDiameter);
                    }
                    break;

                case InkStrokeWidthMode.SimulatedPressure:
                default:
                    if (_lastInputSpeed >= 0.0f)
                    {
                        float targetDiameter = Lerp(
                            _maxDiameter,
                            _minDiameter,
                            SmoothStep01(_lastInputSpeed / _expectedSpeed));
                        float alpha = Math.Clamp(
                            (float)(1.0 - Math.Exp(-deltaTime / SimulatedLagTauSeconds)),
                            0.02f,
                            0.35f);
                        float desiredDiameter = Lerp(_currentDiameter, targetDiameter, alpha);
                        _currentDiameter = 2.0f * ClampRadiusTransition(
                            _currentDiameter * 0.5f,
                            desiredDiameter * 0.5f,
                            _baseDiameter,
                            pointDistance,
                            deltaTime,
                            MaxDiameterChangePerBaseDiameterPerSecond,
                            useTimeClamp: deltaTime > 0.0);
                    }
                    outPressure = ScaleToPressureFactor(_currentDiameter / _baseDiameter);
                    break;
            }

            _lastModeledPoint = point;
            _lastModeledTime = timeSeconds;
            _pointTimes.Add(timeSeconds);
            _lastMovementStopwatchTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            return outPressure;
        }

        /// <summary>
        /// 抬笔收锋（Inkeys Draw3 ApplyLiveTipTaper 终态语义）：
        /// 快速抬笔保留细尾（弧长驱动、深度随尾长自适应），抬笔前已停笔则末段回弹为圆头；
        /// 硬件压感笔迹按半强度叠加。不改变点数与坐标，只重写 PressureFactor。
        /// </summary>
        /// <param name="stroke">待收锋的笔画。</param>
        /// <param name="upTimeSeconds">
        /// 抬笔时刻（与建模点同一时间基准）；缺省时用内部最近一次移动输入的墙钟年龄近似。
        /// </param>
        internal void ApplyTerminalTipTaper(Stroke stroke, double upTimeSeconds = double.NaN)
        {
            if (Mode == InkStrokeWidthMode.Fixed || stroke?.StylusPoints == null)
                return;

            var pts = stroke.StylusPoints;
            int count = pts.Count;
            if (count < 2) return;

            // 无论后续是否重写点集（收锋或停笔回弹），调用后模型即视为最终形态。
            TerminalTaperApplied = true;

            var radii = new float[count];
            var xs = new double[count];
            var ys = new double[count];
            var times = new double[count];
            float baseRadius = _baseDiameter * 0.5f;

            for (int i = 0; i < count; i++)
            {
                xs[i] = pts[i].X;
                ys[i] = pts[i].Y;
                radii[i] = baseRadius * PressureFactorToScale(pts[i].PressureFactor);
                times[i] = i < _pointTimes.Count
                    ? _pointTimes[i]
                    : (i > 0 ? times[i - 1] + 0.004 : 0.0);
            }

            // 抬笔年龄：优先用调用方给的抬笔时刻；否则用最近一次移动输入至今的墙钟间隔。
            // 年龄超过收锋窗口说明抬笔前已经停笔，按 Inkeys「settled lift restores every
            // local width」语义完全回弹，不做收锋也不再重写点集。
            double lastPointTime = times[count - 1];
            double age;
            if (double.IsFinite(upTimeSeconds))
            {
                age = Math.Max(0.0, upTimeSeconds - lastPointTime);
            }
            else
            {
                age = Math.Max(0.0,
                    (System.Diagnostics.Stopwatch.GetTimestamp() - _lastMovementStopwatchTicks)
                    / (double)System.Diagnostics.Stopwatch.Frequency);
            }
            if (age >= TerminalTipTaperDurationSeconds)
                return;

            ApplyArcLengthTipTaper(radii, xs, ys, times, Mode, age, TerminalTipTaperDurationSeconds);
            EnforceCapsuleTangency(radii, xs, ys);

            var updated = new StylusPointCollection(count);
            for (int i = 0; i < count; i++)
            {
                float pf = ScaleToPressureFactor((radii[i] * 2.0f) / _baseDiameter);
                updated.Add(new StylusPoint(xs[i], ys[i], pf));
            }
            stroke.StylusPoints = updated;
            if (stroke.DrawingAttributes != null)
                stroke.DrawingAttributes.IgnorePressure = false;
        }

        internal static void ApplyOfflineSimulatedPressure(Stroke stroke, double sampleRateHz = 120.0)
            => ApplyOfflineSimulatedPressure(stroke, pointTimesSeconds: null, fallbackSampleRateHz: sampleRateHz);

        internal static void ApplyOfflineSimulatedPressure(
            Stroke stroke,
            System.Collections.Generic.IReadOnlyList<double> pointTimesSeconds,
            double fallbackSampleRateHz = 120.0)
        {
            if (stroke?.StylusPoints == null) return;
            var pts = stroke.StylusPoints;
            int count = pts.Count;
            if (count < 2) return;

            bool useProvidedTimes = pointTimesSeconds != null && pointTimesSeconds.Count == count;
            float baseDiameter = (float)Math.Max(0.35, stroke.DrawingAttributes?.Width ?? 3.0);
            double dt = 1.0 / Math.Max(30.0, fallbackSampleRateHz);
            var estimator = new InkeysStrokeWidthEstimator();
            var updated = new StylusPointCollection(count);

            double t0 = useProvidedTimes && double.IsFinite(pointTimesSeconds[0]) ? pointTimesSeconds[0] : 0.0;
            float p0 = estimator.Begin(pts[0].ToPoint(), baseDiameter, t0, InkStrokeWidthMode.SimulatedPressure, 0.5f);
            updated.Add(new StylusPoint(pts[0].X, pts[0].Y, p0));

            double prevTime = t0;
            for (int i = 1; i < count; i++)
            {
                double t;
                if (useProvidedTimes && double.IsFinite(pointTimesSeconds[i]) && pointTimesSeconds[i] >= prevTime)
                {
                    t = pointTimesSeconds[i];
                }
                else
                {
                    t = prevTime + dt;
                }
                prevTime = t;
                var pt = pts[i].ToPoint();
                estimator.ObserveRawInput(pt, 0.5f, t);
                float pf = estimator.AppendModeledPoint(pt, 0.5f, t);
                updated.Add(new StylusPoint(pt.X, pt.Y, pf));
            }

            stroke.StylusPoints = updated;
            estimator.ApplyTerminalTipTaper(stroke);
            if (stroke.DrawingAttributes != null)
                stroke.DrawingAttributes.IgnorePressure = false;
        }

        internal static void ApplyOfflineHardwareSmoothing(Stroke stroke)
        {
            if (stroke?.StylusPoints == null) return;
            var pts = stroke.StylusPoints;
            int count = pts.Count;
            if (count < 2) return;

            float baseDiameter = (float)Math.Max(0.35, stroke.DrawingAttributes?.Width ?? 3.0);
            var updated = new StylusPointCollection(count);

            float prevPressure = float.IsFinite(pts[0].PressureFactor) && pts[0].PressureFactor > 0f
                ? Math.Clamp(pts[0].PressureFactor, 0f, 1f)
                : 0.5f;
            float prevRadius = baseDiameter * 0.5f * PressureFactorToScale(prevPressure);
            Point prevPt = pts[0].ToPoint();
            updated.Add(new StylusPoint(prevPt.X, prevPt.Y, prevPressure));

            // 离线笔画没有真实时间戳，只做空间公切线限速（0.35 * dist），避免用假 120Hz 把快速重压压平。
            for (int i = 1; i < count; i++)
            {
                Point pt = pts[i].ToPoint();
                float dist = (float)Hypot(pt.X - prevPt.X, pt.Y - prevPt.Y);
                float rawPf = float.IsFinite(pts[i].PressureFactor) && pts[i].PressureFactor > 0f
                    ? Math.Clamp(pts[i].PressureFactor, 0f, 1f)
                    : prevPressure;
                float targetRadius = baseDiameter * 0.5f * PressureFactorToScale(rawPf);
                float nextRadius = ClampRadiusTransition(
                    prevRadius, targetRadius, baseDiameter, dist, 0.0,
                    HardwareMaxDiameterChangePerBaseDiameterPerSecond, useTimeClamp: false);
                float nextPf = ScaleToPressureFactor((nextRadius * 2.0f) / baseDiameter);
                updated.Add(new StylusPoint(pt.X, pt.Y, nextPf));
                prevPt = pt;
                prevRadius = nextRadius;
                prevPressure = nextPf;
            }

            stroke.StylusPoints = updated;

            // 离线硬件平滑路径保持既有契约：保留原始硬件压感分布（含尾端最大值），
            // 不叠加收锋。硬件压感的 Inkeys 半强度收锋只在实时路径的终态收锋中生效。
            if (stroke.DrawingAttributes != null)
                stroke.DrawingAttributes.IgnorePressure = false;
        }

        internal static float ClampRadiusTransition(
            float previousRadius,
            float desiredRadius,
            float baseDiameter,
            float pointDistance,
            double deltaTime,
            float maxDiameterChangePerBaseDiameterPerSecond = MaxDiameterChangePerBaseDiameterPerSecond,
            bool useTimeClamp = true)
        {
            float maxRadiusDeltaByDistance = MaxRadiusChangePerPixel * Math.Max(0.0f, pointDistance);
            float maxRadiusDelta = maxRadiusDeltaByDistance;
            if (useTimeClamp)
            {
                float maxRadiusDeltaByTime = 0.5f * Math.Max(0.0f, baseDiameter)
                    * maxDiameterChangePerBaseDiameterPerSecond
                    * (float)Math.Max(0.0, deltaTime);
                maxRadiusDelta = Math.Min(maxRadiusDeltaByTime, maxRadiusDeltaByDistance);
            }
            return previousRadius + Math.Clamp(desiredRadius - previousRadius, -maxRadiusDelta, maxRadiusDelta);
        }

        internal static float ClampRadiusByDistance(float previousRadius, float desiredRadius, float pointDistance)
        {
            if (pointDistance <= 0.000001f) return previousRadius;
            float maxRadiusDelta = CapsuleTangencySlope * pointDistance;
            return previousRadius + Math.Clamp(desiredRadius - previousRadius, -maxRadiusDelta, maxRadiusDelta);
        }

        internal static void EnforceCapsuleTangency(float[] radii, double[] xs, double[] ys)
        {
            int count = radii.Length;
            if (count < 2) return;

            for (int i = 1; i < count; i++)
            {
                float dist = (float)Hypot(xs[i] - xs[i - 1], ys[i] - ys[i - 1]);
                radii[i] = ClampRadiusByDistance(radii[i - 1], radii[i], dist);
            }
            for (int i = count - 1; i > 0; i--)
            {
                float dist = (float)Hypot(xs[i] - xs[i - 1], ys[i] - ys[i - 1]);
                radii[i - 1] = ClampRadiusByDistance(radii[i], radii[i - 1], dist);
            }
        }

        /// <summary>
        /// Inkeys Draw3 ApplyLiveTipTaper 的弧长移植（实时与抬笔终态共用同一算法）：
        /// 以时间窗口 [endTime - liveTipDurationSeconds, endTime] 选出收锋段，按段内弧长
        /// progress 做 SmoothStep 插值；收锋深度随「尾段弧长 / 4×参考半径」自适应
        /// （尾长越长收得越深，最长收至 1 - <see cref="MaxTipTaperDepth"/> = 0.3）；
        /// <see cref="InkStrokeWidthMode.HardwarePressure"/> 按 <see cref="HardwareTaperStrength"/> 半强度叠加。
        /// </summary>
        /// <param name="radii">半径数组，会被就地缩放。</param>
        /// <param name="xs">X 坐标数组。</param>
        /// <param name="ys">Y 坐标数组。</param>
        /// <param name="times">各点时间戳数组（仅用于选窗口，单调即可）。</param>
        /// <param name="widthMode">当前笔宽模式（决定硬件半强度）。</param>
        /// <param name="ageSeconds">
        /// 距最近一次移动输入的年龄：0 表示正在书写/快速抬笔（完整收锋段）；
        /// 达到 liveTipDurationSeconds 时收锋段长度归零（停笔回弹为圆头）。
        /// </param>
        /// <param name="liveTipDurationSeconds">收锋时间窗口长度（Inkeys live_tail_duration_seconds = 0.055）。</param>
        /// <returns>收锋窗口内第一个点的索引；无收锋时返回点数。</returns>
        internal static int ApplyArcLengthTipTaper(
            float[] radii,
            double[] xs,
            double[] ys,
            double[] times,
            InkStrokeWidthMode widthMode,
            double ageSeconds,
            double liveTipDurationSeconds = TerminalTipTaperDurationSeconds)
        {
            int count = radii.Length;
            if (count < 2 || liveTipDurationSeconds <= 0.0) return count;

            double endTime = times[count - 1];
            double tipStartTime = endTime - liveTipDurationSeconds;
            int firstTipIndex = count - 1;
            while (firstTipIndex > 0 && times[firstTipIndex - 1] >= tipStartTime)
                firstTipIndex--; // 沿用 Inkeys 的窗口起点，窗口内至少保留最后一个点。

            double sourceLength = 0.0;
            float referenceRadius = radii[firstTipIndex];
            for (int index = firstTipIndex + 1; index < count; index++)
            {
                sourceLength += Hypot(xs[index] - xs[index - 1], ys[index] - ys[index - 1]);
                if (radii[index] > referenceRadius) referenceRadius = radii[index];
            }
            if (sourceLength <= 0.0 || referenceRadius <= 0.0) return count;

            double effectiveLength = sourceLength * (1.0 - SmoothStep01(
                (float)(ageSeconds / liveTipDurationSeconds)));
            if (effectiveLength <= 0.0) return firstTipIndex; // 停笔年龄超窗：整段回弹，不做收锋。

            float tipScale = 1.0f - MaxTipTaperDepth * SmoothStep01(
                (float)(effectiveLength / (4.0 * referenceRadius)));
            double taperStart = sourceLength - effectiveLength;
            double arcLength = 0.0;
            for (int index = firstTipIndex + 1; index < count; index++)
            {
                double distance = Hypot(xs[index] - xs[index - 1], ys[index] - ys[index - 1]);
                double nextArcLength = arcLength + distance;
                float progress = (float)((nextArcLength - taperStart) / effectiveLength);
                float scale = Lerp(1.0f, tipScale, SmoothStep01(progress));
                if (widthMode == InkStrokeWidthMode.HardwarePressure)
                    scale = 1.0f - HardwareTaperStrength * (1.0f - scale);
                radii[index] *= scale;
                arcLength = nextArcLength;
            }
            return firstTipIndex;
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

        private static float Lerp(float from, float to, float ratio) => from + (to - from) * ratio;

        private static float SmoothStep01(float value)
        {
            value = Math.Clamp(value, 0.0f, 1.0f);
            return value * value * (3.0f - 2.0f * value);
        }
    }
}
