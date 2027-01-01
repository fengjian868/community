using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ink_Canvas.Helpers
{
    public class VisualCanvas : FrameworkElement
    {
        private readonly List<Visual> _visuals = new List<Visual>();

        protected override Visual GetVisualChild(int index)
        {
            if (index < 0 || index >= _visuals.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _visuals[index];
        }

        protected override int VisualChildrenCount => _visuals.Count;

        public VisualCanvas()
        {
            // Avoid parent BitmapCache while active drawing is mutated every frame.
            // It can force expensive full-subtree recache during touch ink.
            CacheMode = null;

            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
            // 墨迹必须抗锯齿：Aliased 会让笔迹边缘呈台阶状，多指书写时尤其明显。
            RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
            RenderOptions.SetCachingHint(this, CachingHint.Unspecified);
        }

        public void AddVisual(Visual visual)
        {
            if (visual == null) return;
            _visuals.Add(visual);
            AddVisualChild(visual);
        }

        public void RemoveVisual(Visual visual)
        {
            if (visual == null) return;
            if (!_visuals.Remove(visual)) return;
            RemoveVisualChild(visual);
        }

        public void Clear()
        {
            foreach (var visual in _visuals)
            {
                RemoveVisualChild(visual);
            }
            _visuals.Clear();
        }

        public IReadOnlyList<Visual> Visuals => _visuals;
    }

    /// <summary>
    /// 用于显示笔迹的类
    /// </summary>
    public class StrokeVisual
    {
        private int _lastCommittedPointCount = 0;
        private int _lastRenderedPointCount = -1;
        private bool _suppressVisualRendering;
        private bool _suppressedVisualCleared;
        private VisualCanvas _visualCanvas;
        private DrawingVisual _predictionVisual;
        private readonly List<Point> _predictionPoints = new List<Point>();
        private bool _predictionDirty;
        private readonly Dictionary<Color, SolidColorBrush> _brushCache =
            new Dictionary<Color, SolidColorBrush>();
        // Pressure changes can produce a nearly unique floating-point width for every segment.
        // Quantize to 1/16 DIP so nearby widths reuse the same frozen Pen during multi-touch drawing.
        private const double PenThicknessQuantization = 16.0;
        private readonly Dictionary<(Color Color, int ThicknessSixteenths), Pen> _activePenCache =
            new Dictionary<(Color Color, int ThicknessSixteenths), Pen>();
        private readonly Action _dispatcherProbeAction;
        private DispatcherOperation _dispatcherProbeOperation;
        private long _dispatcherProbeStartedAt;
        private double _dispatcherProbeDelayMs;

        // ---- Inkeys 实时笔锋（L0/L1 同构）----
        // 与 Inkeys Draw3 一致：已离开收锋窗口的点作为「稳定段」走追加式视觉；
        // 仍在 55ms 收锋窗口内的尾部每帧用弧长收锋半径重建到独立 _tailVisual，
        // 停笔时尾部随年龄回弹为圆头，抬笔后由估算器终态收锋一次性写入模型。
        private readonly List<double> _pointTimesSec = new List<double>();
        private readonly List<float> _lastTailRadii = new List<float>();
        private int _lastTailFirstIndex = -1;
        private int _lastTailPointCount = -1;
        private DrawingVisual _tailVisual;
        private InkeysStrokeWidthEstimator _liveTaperEstimator;

        /// <summary>
        /// 实时笔锋估算器（由实时笔宽路径在落笔时注入）。为 null 或模式为
        /// <see cref="InkStrokeWidthMode.Fixed"/> 时湿墨与旧版行为完全一致。
        /// </summary>
        internal InkeysStrokeWidthEstimator LiveTaperEstimator
        {
            get => _liveTaperEstimator;
            set
            {
                if (ReferenceEquals(_liveTaperEstimator, value)) return;
                _liveTaperEstimator = value;
                ClearLiveTailVisual();
            }
        }

        internal static double CurrentStopwatchSeconds =>
            Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        internal event Action<StrokeVisual> Redrawn;

        /// <summary>
        ///     创建显示笔迹的类
        /// </summary>
        public StrokeVisual() : this(new DrawingAttributes
        {
            Color = Colors.Red,
            //FitToCurve = true,
            Width = 3,
            Height = 3
        })
        {
        }

        /// <summary>
        /// 创建显示笔迹的类
        /// </summary>
        /// <param name="drawingAttributes"></param>
        public StrokeVisual(DrawingAttributes drawingAttributes)
        {
            _drawingAttributes = drawingAttributes;
            _dispatcherProbeAction = CompleteDispatcherProbe;
        }

        /// <summary>
        /// 设置或获取显示的笔迹
        /// </summary>
        public Stroke Stroke { set; get; }

        /// <summary>
        /// 标记当前实时采集的是激光笔笔迹：不在常规 WPF VisualCanvas / InkLiveRender /
        /// GPU DComp 覆盖层绘制单层半透明线条，而是实时交给 InkFadeManager 渲染 3 层霓虹发光效果。
        /// </summary>
        public bool IsLaserStroke { get; set; }
        internal IReadOnlyList<Point> PredictionPoints => _predictionPoints;

        /// <summary>
        /// When the DirectComposition live overlay owns wet ink, the WPF visual
        /// layer is skipped and only point collection remains on the UI thread.
        /// </summary>
        public bool SuppressVisualRendering
        {
            get => _suppressVisualRendering;
            set
            {
                if (_suppressVisualRendering == value)
                    return;
                _suppressVisualRendering = value;
                if (value && _visualCanvas != null && !_suppressedVisualCleared)
                {
                    InkLiveRender.ClearStroke(this);
                    _visualCanvas.Clear();
                    ClearLiveTailVisual();
                    _predictionVisual = null;
                    _predictionPoints.Clear();
                    _predictionDirty = false;
                    _suppressedVisualCleared = true;
                }
            }
        }

        internal int PointCount => Stroke?.StylusPoints.Count ?? 0;
        internal int ActivePointCount => Math.Max(0, PointCount - _lastCommittedPointCount);
        internal int LastCommittedPointCount => _lastCommittedPointCount;

        internal Dispatcher Dispatcher => _visualCanvas?.Dispatcher;

        internal void BeginDispatcherProbe(long startedAt)
        {
            if (_dispatcherProbeOperation?.Status == DispatcherOperationStatus.Pending)
                _dispatcherProbeOperation.Abort();
            _dispatcherProbeStartedAt = startedAt;
            _dispatcherProbeDelayMs = 0;
            _dispatcherProbeOperation = Dispatcher?.BeginInvoke(
                DispatcherPriority.Render,
                _dispatcherProbeAction);
        }

        internal double DispatcherProbeDelayMs => _dispatcherProbeDelayMs;

        private void CompleteDispatcherProbe()
        {
            var startedAt = _dispatcherProbeStartedAt;
            if (startedAt != 0L)
                _dispatcherProbeDelayMs = (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency;
        }

        internal void InvalidateVisual()
        {
            // DrawingVisual 的内容变更由 RenderOpen 自己精确标脏（新旧内容包围盒）；
            // 以前这里对整块 VisualCanvas 调 InvalidateVisual，会把整个画布范围牵进脏区，
            // 多指远距离书写时两指的脏矩形并集接近整屏，软件合成成本随之暴涨。
            // 因此不再做任何事：保留方法只为兼容调度器调用。
        }

        /// <summary>
        /// 设置关联的VisualCanvas
        /// </summary>
        public void SetVisualCanvas(VisualCanvas visualCanvas)
        {
            _visualCanvas = visualCanvas;
        }

        /// <summary>
        /// 在笔迹中添加点
        /// </summary>
        /// <param name="point"></param>
        public void Add(StylusPoint point)
        {
            if (Stroke == null)
            {
                var collection = new StylusPointCollection { point };
                Stroke = new Stroke(collection) { DrawingAttributes = _drawingAttributes };
                if (IsLaserStroke && !Stroke.ContainsPropertyData(InkFadeManager.LaserRenderModeGuid))
                    Stroke.AddPropertyData(InkFadeManager.LaserRenderModeGuid, true);
                _pointTimesSec.Clear();
            }
            else
            {
                Stroke.StylusPoints.Add(point);
            }
            // 每个湿墨点记录本地墙钟秒，供实时笔锋收锋窗口使用（与模型点集一一对应）。
            _pointTimesSec.Add(CurrentStopwatchSeconds);
        }

        /// <summary>
        /// 绘制点段到新的DrawingVisual
        /// </summary>
        internal static double PressureToVisualScale(float pressureFactor, bool ignorePressure)
        {
            if (ignorePressure)
                return 1.0;
            // 与 WPF Stroke.GetGeometry() 及 GPU 干墨迹着色器完全一致：0.25 + 1.5 * clamp(p, 0, 1)。
            float clamped = Math.Clamp(pressureFactor, 0f, 1f);
            return 0.25 + 1.5 * clamped;
        }

        private SolidColorBrush GetBrush(Color color)
        {
            if (_brushCache.TryGetValue(color, out var brush))
                return brush;

            brush = new SolidColorBrush(color);
            if (brush.CanFreeze)
                brush.Freeze();
            _brushCache[color] = brush;
            return brush;
        }

        private Pen GetPen(Color color, double thickness)
        {
            var thicknessSixteenths = Math.Max(
                1,
                (int)Math.Round(thickness * PenThicknessQuantization));
            var key = (color, thicknessSixteenths);
            if (_activePenCache.TryGetValue(key, out var pen))
                return pen;

            var quantizedThickness = thicknessSixteenths / PenThicknessQuantization;
            pen = new Pen(GetBrush(color), quantizedThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            if (pen.CanFreeze)
                pen.Freeze();
            _activePenCache[key] = pen;
            return pen;
        }

        private DrawingVisual CreateDrawingVisual()
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.LowQuality);
            // 与 VisualCanvas 保持一致：活跃墨迹抗锯齿，避免笔迹边缘出现台阶。
            RenderOptions.SetEdgeMode(visual, EdgeMode.Unspecified);
            RenderOptions.SetCachingHint(visual, CachingHint.Unspecified);
            return visual;
        }

        /// <summary>
        /// 把新增点段交给独立墨水线程绘制（希沃 DynamicRenderer 同构）。
        /// 返回 false 表示墨水线程不可用，调用方需要回退到主线程自绘。
        /// </summary>
        private bool TryRenderToInkThread(int startIndex, int endIndex, bool replace)
        {
            if (!InkLiveRender.Enabled || !InkLiveRender.IsReady) return false;
            if (Stroke == null || _visualCanvas == null) return false;

            var points = Stroke.StylusPoints;
            if (points.Count == 0) return false;
            if (startIndex < 0) startIndex = 0;
            if (endIndex > points.Count) endIndex = points.Count;
            if (startIndex >= endIndex) return true;

            var drawingAttributes = Stroke.DrawingAttributes;
            var ignorePressure = drawingAttributes.IgnorePressure;
            var livePoints = new InkLivePoint[endIndex - startIndex];
            for (var i = startIndex; i < endIndex; i++)
            {
                // Thickness 只在内部几何算法不可用时用于回退绘制，口径与主线程自绘保持一致。
                var scale = PressureToVisualScale(points[i].PressureFactor, ignorePressure);
                livePoints[i - startIndex] = new InkLivePoint
                {
                    X = (float)points[i].X,
                    Y = (float)points[i].Y,
                    Pressure = points[i].PressureFactor,
                    Thickness = Math.Max(0.35, drawingAttributes.Width * scale)
                };
            }

            var style = new InkLiveStrokeStyle
            {
                Color = drawingAttributes.Color,
                Width = drawingAttributes.Width,
                Height = drawingAttributes.Height,
                FitToCurve = drawingAttributes.FitToCurve,
                IgnorePressure = ignorePressure,
                IsHighlighter = drawingAttributes.IsHighlighter,
                StylusTipRectangle = drawingAttributes.StylusTip == StylusTip.Rectangle
            };

            return InkLiveRender.Submit(this, livePoints, style, replace);
        }

        private void DrawSegment(DrawingVisual visual, int startIndex, int endIndex)
        {
            if (visual == null) return;
            using (var dc = visual.RenderOpen())
                DrawSegments(dc, startIndex, endIndex);
        }

        private void DrawSegments(DrawingContext dc, int startIndex, int endIndex)
        {
            if (Stroke == null || Stroke.StylusPoints.Count == 0 || dc == null) return;
            if (startIndex >= endIndex || startIndex < 0 || endIndex > Stroke.StylusPoints.Count) return;

            var points = Stroke.StylusPoints;
            var drawingAttributes = Stroke.DrawingAttributes;
            var ignorePressure = drawingAttributes.IgnorePressure;

            {
                if (endIndex - startIndex >= 2)
                {
                    // Adjacent segments share a point: carry its pressure scale forward
                    // instead of recalculating it for both sides of every segment.
                    var previousScale = PressureToVisualScale(points[startIndex].PressureFactor, ignorePressure);
                    for (int i = startIndex; i < endIndex - 1 && i < points.Count - 1; i++)
                    {
                        var nextPointIndex = i + 1;
                        var nextScale = PressureToVisualScale(points[nextPointIndex].PressureFactor, ignorePressure);
                        var startPoint = new Point(points[i].X, points[i].Y);
                        var endPoint = new Point(points[nextPointIndex].X, points[nextPointIndex].Y);
                        var thickness = Math.Max(0.35, drawingAttributes.Width * (previousScale + nextScale) / 2.0);
                        dc.DrawLine(GetPen(drawingAttributes.Color, thickness), startPoint, endPoint);
                        previousScale = nextScale;
                    }
                }
                else if (endIndex - startIndex == 1 && startIndex < points.Count)
                {
                    var point = points[startIndex];
                    var s = PressureToVisualScale(point.PressureFactor, ignorePressure);
                    dc.DrawEllipse(GetBrush(drawingAttributes.Color), null, new Point(point.X, point.Y),
                        drawingAttributes.Width * s / 2, drawingAttributes.Height * s / 2);
                }
            }
        }

        /// <summary>
        /// 追加式重绘：每帧只把「新增的点段」画进一个新的 DrawingVisual，旧视觉完全不动。
        /// 以前是每帧重开同一个活跃 Visual 并重画最近一段点，WPF 会把旧内容包围盒与新内容
        /// 包围盒一起标脏，快速书写时这段区间很长，多指拉开时还会并成接近整屏。
        /// 追加式只标脏新增段，与希沃 DynamicRenderer 的做法一致。
        /// </summary>
        public void Redraw(bool forceRedraw = false)
        {
            RealtimeInkFrameScheduler.RecordInkTick();

            if (Stroke == null || _visualCanvas == null) return;

            var currentPointCount = Stroke.StylusPoints.Count;
            if (currentPointCount == 0) return;

            if (IsLaserStroke)
            {
                if (!_suppressedVisualCleared)
                {
                    InkLiveRender.ClearStroke(this);
                    _visualCanvas.Clear();
                    ClearLiveTailVisual();
                    _predictionVisual = null;
                    _suppressedVisualCleared = true;
                }
                _predictionDirty = false;
                _lastRenderedPointCount = currentPointCount;
                _lastCommittedPointCount = currentPointCount;
                Redrawn?.Invoke(this);
                return;
            }
            if (!_suppressVisualRendering && _suppressedVisualCleared)
            {
                _suppressedVisualCleared = false;
                RebuildAll();
                return;
            }
            if (_suppressVisualRendering)
            {
                if (!_suppressedVisualCleared)
                {
                    InkLiveRender.ClearStroke(this);
                    _visualCanvas.Clear();
                    ClearLiveTailVisual();
                    _predictionVisual = null;
                    _predictionPoints.Clear();
                    _predictionDirty = false;
                    _suppressedVisualCleared = true;
                }
                _lastRenderedPointCount = currentPointCount;
                _lastCommittedPointCount = currentPointCount;
                Redrawn?.Invoke(this);
                return;
            }

            if (forceRedraw || currentPointCount < _lastRenderedPointCount)
            {
                RebuildAll();
                return;
            }

            // Inkeys 实时笔锋：55ms 收锋窗口内的点每帧重建到尾部视觉；窗口之外的点
            // 按追加式稳定段绘制。估算器缺失/固定笔宽/点集被外部改写时退化为旧行为。
            int taperTailStart = ResolveLiveTaperTailStart(currentPointCount);
            int settledEnd = taperTailStart < currentPointCount
                ? Math.Max(_lastRenderedPointCount, Math.Min(taperTailStart, currentPointCount))
                : currentPointCount;

            if (currentPointCount == _lastRenderedPointCount)
            {
                // 无新点：停笔回弹仍需逐帧刷新尾部，半径收敛后自动停止自调度。
                bool tailRedrawn = RenderLiveTail(taperTailStart, currentPointCount);
                if (_predictionDirty) RenderPredictionVisual();
                if (tailRedrawn) Redrawn?.Invoke(this);
                return;
            }

            var startedAt = RealtimeInkPerformanceMonitor.IsDebugLoggingEnabled ? Stopwatch.GetTimestamp() : 0L;
            var gen0CollectionCountStart = startedAt != 0L ? GC.CollectionCount(0) : -1;
            var gen1CollectionCountStart = startedAt != 0L ? GC.CollectionCount(1) : -1;
            var gen2CollectionCountStart = startedAt != 0L ? GC.CollectionCount(2) : -1;
            try
            {
                bool settledAppended = false;
                if (settledEnd > _lastRenderedPointCount)
                {
                    // 与上一段的最后一个点连起来，避免相邻视觉之间出现断点。
                    var startIndex = _lastRenderedPointCount <= 0 ? 0 : _lastRenderedPointCount - 1;
                    if (!TryRenderToInkThread(startIndex, settledEnd, false))
                    {
                        var visual = CreateDrawingVisual();
                        DrawSegment(visual, startIndex, settledEnd);
                        _visualCanvas.AddVisual(visual);
                    }

                    _lastRenderedPointCount = settledEnd;
                    _lastCommittedPointCount = settledEnd;
                    settledAppended = true;
                }

                bool tailRedrawn = RenderLiveTail(taperTailStart, currentPointCount);
                if (_predictionDirty) RenderPredictionVisual();
                if (settledAppended || tailRedrawn) Redrawn?.Invoke(this);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally
            {
                if (startedAt != 0L)
                {
                    RealtimeInkPerformanceMonitor.RecordRedraw(
                        this,
                        Stopwatch.GetTimestamp() - startedAt,
                        false,
                        forceRedraw,
                        gen0CollectionCountStart,
                        gen1CollectionCountStart,
                        gen2CollectionCountStart);
                }
            }
        }

        /// <summary>
        /// 计算实时笔锋收锋窗口的起点索引（窗口内第一个点，即 Inkeys 的 firstTipIndex）。
        /// 窗口判定与 <see cref="InkeysStrokeWidthEstimator.ApplyArcLengthTipTaper"/> 完全同口径：
        /// 用最后一个点的时间减去收锋窗口时长扫描，保证桥接点不会被收锋缩放。
        /// 估算器缺失 / 固定笔宽 / 点集与本地时间戳失同步时返回 currentPointCount（无尾部）。
        /// </summary>
        private int ResolveLiveTaperTailStart(int currentPointCount)
        {
            var estimator = _liveTaperEstimator;
            if (estimator == null
                || estimator.Mode == InkStrokeWidthMode.Fixed
                || Stroke == null
                || Stroke.DrawingAttributes == null
                || Stroke.DrawingAttributes.IgnorePressure
                || currentPointCount < 2
                || _pointTimesSec.Count != currentPointCount)
                return currentPointCount;

            double tipStartTime = _pointTimesSec[currentPointCount - 1]
                - InkeysStrokeWidthEstimator.TerminalTipTaperDurationSeconds;
            int tailStart = currentPointCount - 1;
            while (tailStart > 0 && _pointTimesSec[tailStart - 1] >= tipStartTime) tailStart--;
            // 已进入稳定段的点不能回到尾部：窗口起点单调推进。
            return Math.Max(tailStart, Math.Max(0, _lastRenderedPointCount));
        }

        /// <summary>
        /// 重建实时笔锋尾部视觉（Inkeys L0 同构）：对收锋窗口内的点按弧长收锋半径重绘，
        /// 含一个未收锋的桥接点与稳定段衔接。停笔回弹期间逐帧刷新，半径收敛后自动停止。
        /// 返回 true 表示本轮实际重绘了视觉。
        /// </summary>
        private bool RenderLiveTail(int tailStart, int currentPointCount)
        {
            if (Stroke == null || _visualCanvas == null || IsLaserStroke
                || _suppressVisualRendering || _suppressedVisualCleared)
            {
                ClearLiveTailVisual();
                return false;
            }

            var estimator = _liveTaperEstimator;
            var drawingAttributes = Stroke.DrawingAttributes;
            if (estimator == null
                || estimator.Mode == InkStrokeWidthMode.Fixed
                || drawingAttributes == null
                || drawingAttributes.IgnorePressure
                || currentPointCount < 2
                || _pointTimesSec.Count != currentPointCount)
            {
                ClearLiveTailVisual();
                return false;
            }

            int firstTailIndex = Math.Max(0, tailStart - 1); // 桥接点不收锋，避免与稳定段断开。
            int tailCount = currentPointCount - firstTailIndex;
            if (tailCount < 2)
            {
                ClearLiveTailVisual();
                return false;
            }

            var pts = Stroke.StylusPoints;
            double baseWidth = Math.Max(0.35, drawingAttributes.Width);

            var xs = new double[tailCount];
            var ys = new double[tailCount];
            var times = new double[tailCount];
            var unscaledRadii = new float[tailCount];
            for (int i = 0; i < tailCount; i++)
            {
                int sourceIndex = firstTailIndex + i;
                xs[i] = pts[sourceIndex].X;
                ys[i] = pts[sourceIndex].Y;
                times[i] = _pointTimesSec[sourceIndex];
                unscaledRadii[i] = (float)(baseWidth * 0.5
                    * PressureToVisualScale(pts[sourceIndex].PressureFactor, ignorePressure: false));
            }

            // 与估算器终态收锋同一套年龄语义：书写中 age≈0（完整收锋段），停笔随年龄回弹。
            double age = Math.Max(0.0, CurrentStopwatchSeconds - _pointTimesSec[currentPointCount - 1]);
            var radii = (float[])unscaledRadii.Clone();
            if (!estimator.TerminalTaperApplied)
            {
                // 抬笔终态收锋执行后模型 PressureFactor 已是最终形态，直接按模型半径绘制，
                // 避免提交前最后一帧被二次收锋。
                InkeysStrokeWidthEstimator.ApplyArcLengthTipTaper(
                    radii, xs, ys, times, estimator.Mode, age);
            }

            // 与 Inkeys AreL0VisualsClose 同口径：半径收敛（含完全回弹）就跳过重绘，不再制造脏区。
            // 窗口推进但点数不变时点集已经不同，必须重绘，不能复用上一帧视觉。
            bool unchanged = _lastTailRadii.Count == tailCount
                && _lastTailFirstIndex == firstTailIndex
                && _lastTailPointCount == currentPointCount;
            if (unchanged)
            {
                for (int i = 0; i < tailCount; i++)
                {
                    if (Math.Abs(radii[i] - _lastTailRadii[i])
                        > InkeysStrokeWidthEstimator.VisualStableRadiusEpsilonPx)
                    {
                        unchanged = false;
                        break;
                    }
                }
            }
            if (unchanged) return false;

            if (_tailVisual == null)
            {
                _tailVisual = CreateDrawingVisual();
                _visualCanvas.AddVisual(_tailVisual);
            }
            else
            {
                var visuals = _visualCanvas.Visuals;
                if (visuals.Count == 0 || !ReferenceEquals(visuals[visuals.Count - 1], _tailVisual))
                {
                    // 新稳定段视觉被追加到尾部视觉之后，重新置顶避免尾部被盖住。
                    _visualCanvas.RemoveVisual(_tailVisual);
                    _visualCanvas.AddVisual(_tailVisual);
                }
            }

            using (var dc = _tailVisual.RenderOpen())
            {
                // 与 DrawSegments 同口径：相邻段共享点，粗细取两端视觉宽度的平均值。
                double previousScale = unscaledRadii[0] * 2.0 / baseWidth;
                for (int i = 1; i < tailCount; i++)
                {
                    double nextScale = radii[i] * 2.0 / baseWidth;
                    double thickness = Math.Max(0.35, baseWidth * (previousScale + nextScale) / 2.0);
                    dc.DrawLine(
                        GetPen(drawingAttributes.Color, thickness),
                        new Point(xs[i - 1], ys[i - 1]),
                        new Point(xs[i], ys[i]));
                    previousScale = nextScale;
                }
            }

            _lastTailRadii.Clear();
            _lastTailRadii.AddRange(radii);
            _lastTailFirstIndex = firstTailIndex;
            _lastTailPointCount = currentPointCount;

            bool fullyRestored = true;
            for (int i = 0; i < tailCount; i++)
            {
                if (Math.Abs(radii[i] - unscaledRadii[i])
                    > InkeysStrokeWidthEstimator.VisualStableRadiusEpsilonPx)
                {
                    fullyRestored = false;
                    break;
                }
            }
            // 停笔回弹未收敛时自调度下一帧；收敛或画布被移除后自然停止。
            if (!fullyRestored
                && age < InkeysStrokeWidthEstimator.TerminalTipTaperDurationSeconds
                && _visualCanvas.Parent != null)
            {
                RealtimeInkFrameScheduler.RequestRedraw(this);
            }
            return true;
        }

        private void ClearLiveTailVisual()
        {
            _lastTailRadii.Clear();
            _lastTailFirstIndex = -1;
            _lastTailPointCount = -1;
            if (_tailVisual == null) return;
            _visualCanvas?.RemoveVisual(_tailVisual);
            _tailVisual = null;
        }

        /// <summary>整笔重建：清空全部视觉，把当前点集一次性画成一个 DrawingVisual。</summary>
        private void RebuildAll()
        {
            if (Stroke == null || _visualCanvas == null) return;

            _visualCanvas.Clear();
            ClearLiveTailVisual();
            _predictionVisual = null;
            _lastRenderedPointCount = -1;
            _lastCommittedPointCount = 0;

            var count = Stroke.StylusPoints.Count;
            if (count == 0)
            {
                InkLiveRender.ClearStroke(this);
                return;
            }
            if (_suppressVisualRendering || IsLaserStroke)
            {
                InkLiveRender.ClearStroke(this);
                _predictionVisual = null;
                _predictionPoints.Clear();
                _predictionDirty = false;
                _suppressedVisualCleared = true;
                _lastRenderedPointCount = count;
                _lastCommittedPointCount = count;
                Redrawn?.Invoke(this);
                return;
            }

            if (InkLiveRender.Enabled && InkLiveRender.IsReady)
            {
                if (!TryRenderToInkThread(0, count, true))
                {
                    InkLiveRender.ClearStroke(this);
                    var fallbackVisual = CreateDrawingVisual();
                    DrawSegment(fallbackVisual, 0, count);
                    _visualCanvas.AddVisual(fallbackVisual);
                }
            }
            else
            {
                InkLiveRender.ClearStroke(this);
                var visual = CreateDrawingVisual();
                DrawSegment(visual, 0, count);
                _visualCanvas.AddVisual(visual);
            }

            _lastRenderedPointCount = count;
            _lastCommittedPointCount = count;
            _suppressedVisualCleared = false;
            if (_predictionPoints.Count > 0)
            {
                _predictionDirty = true;
                RenderPredictionVisual();
            }
            Redrawn?.Invoke(this);
        }

        public void SetPredictionPoints(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count < 2)
            {
                if (_predictionPoints.Count == 0) return;
                _predictionPoints.Clear();
                _predictionDirty = true;
                return;
            }

            _predictionPoints.Clear();
            for (int i = 0; i < points.Count; i++)
                _predictionPoints.Add(points[i]);
            _predictionDirty = true;
        }

        public void ClearPrediction()
        {
            if (_predictionPoints.Count == 0 && _predictionVisual == null && !_predictionDirty)
                return;

            _predictionPoints.Clear();
            _predictionDirty = false;
            if (_predictionVisual != null)
            {
                using (_predictionVisual.RenderOpen())
                {
                }
            }
            if (InkLiveRender.Enabled && InkLiveRender.IsReady)
                InkLiveRender.ClearPrediction(this);
        }

        private void RenderPredictionVisual()
        {
            _predictionDirty = false;
            if (Stroke == null || _visualCanvas == null || IsLaserStroke) return;

            var drawingAttributes = Stroke.DrawingAttributes;
            if (InkLiveRender.Enabled && InkLiveRender.IsReady)
            {
                if (_predictionPoints.Count < 2)
                {
                    InkLiveRender.ClearPrediction(this);
                    return;
                }

                var ignorePressure = drawingAttributes.IgnorePressure;
                var endScale = Stroke.StylusPoints.Count > 0
                    ? PressureToVisualScale(Stroke.StylusPoints[Stroke.StylusPoints.Count - 1].PressureFactor, ignorePressure)
                    : 1.0;
                double thickness = Math.Max(0.35, drawingAttributes.Width * endScale);
                var segments = new InkLiveSegment[_predictionPoints.Count - 1];
                for (int i = 0; i < _predictionPoints.Count - 1; i++)
                {
                    segments[i] = new InkLiveSegment
                    {
                        X1 = (float)_predictionPoints[i].X,
                        Y1 = (float)_predictionPoints[i].Y,
                        X2 = (float)_predictionPoints[i + 1].X,
                        Y2 = (float)_predictionPoints[i + 1].Y,
                        Thickness = thickness,
                        IsDot = false
                    };
                }
                InkLiveRender.SubmitPrediction(this, segments, drawingAttributes.Color);
                return;
            }

            if (_predictionVisual == null)
            {
                _predictionVisual = CreateDrawingVisual();
                _visualCanvas.AddVisual(_predictionVisual);
            }

            using (var dc = _predictionVisual.RenderOpen())
            {
                if (_predictionPoints.Count < 2) return;
                var ignorePressure = drawingAttributes.IgnorePressure;
                var endScale = Stroke.StylusPoints.Count > 0
                    ? PressureToVisualScale(Stroke.StylusPoints[Stroke.StylusPoints.Count - 1].PressureFactor, ignorePressure)
                    : 1.0;
                double thickness = Math.Max(0.35, drawingAttributes.Width * endScale);
                var pen = GetPen(drawingAttributes.Color, thickness);
                for (int i = 0; i < _predictionPoints.Count - 1; i++)
                    dc.DrawLine(pen, _predictionPoints[i], _predictionPoints[i + 1]);
            }
        }

        /// <summary>强制重绘。当点数回退（如停顿拉直替换 StylusPoints）时整笔重建。</summary>
        public void ForceRedraw()
        {
            if (Stroke == null || _visualCanvas == null) return;

            RealtimeInkFrameScheduler.RecordInkTick();
            RealtimeInkPerformanceMonitor.RecordForceRedraw(this);
            RebuildAll();
        }

        private readonly DrawingAttributes _drawingAttributes;

    }
}
