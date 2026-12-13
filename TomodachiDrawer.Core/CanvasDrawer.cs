using System.Diagnostics;
using Google.OrTools.ConstraintSolver;
using SkiaSharp;
using TomodachiDrawer.Core.ImageProcessing;
using TomodachiDrawer.Core.ImageProcessing.Denoising;
using TomodachiDrawer.Core.Models;
using TomodachiDrawer.Core.OutputSinks;

namespace TomodachiDrawer.Core
{
    public partial class CanvasDrawer
    {
        public const int CanvasWidth = 256;
        public const int CanvasHeight = 256;

        // Avg px/click above which bucket is assumed to win without racing plain.
        public const int BucketSkipComparisonAverageZonePixelThreshold = 350;

        // Used for testing/tweaking of the above value.
        private const bool BucketSkipComparisonEnabled = true;

        private int _cursorX = 0;
        private int _cursorY = 0;

        /// <summary>
        /// Canvas position the physical cursor starts at when <see cref="DrawImage"/>
        /// begins. Default (0, 0): the top-left corner, which is where the cursor
        /// is after homing or manual setup (the single-image flow). A chained
        /// drawing starts centered on a fresh canvas, so the chain sets this to
        /// the per-type center offset (e.g. 129, 129 on the 256 canvas — see
        /// <see cref="CreationTypeInfo"/>). The router is delta-based, so this
        /// is the only thing that has to change: every move is measured from
        /// wherever the cursor actually starts.
        /// </summary>
        public int CursorStartX { get; set; } = 0;

        /// <summary>See <see cref="CursorStartX"/>.</summary>
        public int CursorStartY { get; set; } = 0;

        private readonly ISwitchOutput _realOutput;
        private readonly ColourPalette _palette;
        private readonly CanvasToolbar _toolbar;
        private readonly Action<string> _log;
        private readonly SwitchVersion _switchVersion;
        private bool _earlyExitEnabled = true;
        private double _earlyExitRateCoefficient = EarlyExitRateCoefficient;
        private int _earlyExitSolutionsDistance = EarlyExitSolutionsDistance;

        /// <summary>
        /// Draw-phase tap hold/release (Switch 2 / Switch 1). Dec 13 2026
        /// pacing fix: at the default 25/25 ms taps the game falls ~25%
        /// behind the board over a long drawing (~150 s behind by the end of
        /// a ~10-minute drawing on Switch 2), i.e. it needs ~67 ms to process
        /// each input while the board sends one every 50 ms. Pacing every
        /// canvas input at 80 ms (Switch 2) / 100 ms (Switch 1) keeps the
        /// game in sync instead of letting a backlog build up to the
        /// save/bucket transitions — and the longer hold (40/50 ms vs 25 ms)
        /// spans more of the game's input polls, so a press is less likely to
        /// be missed outright. Applies to canvas movement and paint taps
        /// only: menu/interlude taps stay at the 25/25 defaults (the menus
        /// already wait seconds after each tap), and toolbar/colour-picker
        /// navigation keeps its own delays.
        /// </summary>
        private float DrawTapHoldMs => _switchVersion == SwitchVersion.Switch1 ? 50f : 40f;

        /// <summary>See <see cref="DrawTapHoldMs"/>.</summary>
        private float DrawTapReleaseMs => _switchVersion == SwitchVersion.Switch1 ? 50f : 40f;

        /// <summary>A D-pad tap at draw-phase pacing (see <see cref="DrawTapHoldMs"/>).</summary>
        private void DrawTap(ISwitchOutput output, DPad dir) =>
            output.Tap(dir, DrawTapHoldMs, DrawTapReleaseMs);

        /// <summary>A button tap at draw-phase pacing (see <see cref="DrawTapHoldMs"/>).</summary>
        private void DrawTap(ISwitchOutput output, Button btn) =>
            output.Tap(btn, DrawTapHoldMs, DrawTapReleaseMs);

        /// <summary>Fired per layer once a bucket-vs-plain decision (skip or race) is made. For ui side telemetry.</summary>
        public Action<BucketRouteDecision>? OnBucketDecision { get; set; }

        public CanvasDrawer(
            ISwitchOutput outputSink,
            SwitchVersion switchVersion,
            Action<string>? logger = null
        )
        {
            _realOutput = outputSink;
            _palette = new(outputSink);
            _toolbar = new(outputSink, switchVersion);
            _log = logger ?? Console.WriteLine;

            if (switchVersion == SwitchVersion.None)
                throw new ArgumentOutOfRangeException(
                    nameof(switchVersion),
                    "Switch version must be set."
                );

            _switchVersion = switchVersion;
        }

        public async Task DrawImage(
            SKBitmap image,
            DrawImageSettings settings,
            CancellationToken cancellationToken = default
        )
        {
            if (image.Width > CanvasWidth || image.Height > CanvasHeight)
                throw new InvalidDataException(
                    $"Image too big. Max is {CanvasWidth}x{CanvasHeight}."
                );
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
                settings.TSPTimeLimit,
                0.0f,
                nameof(settings.TSPTimeLimit)
            );

            _earlyExitEnabled = settings.EarlyExitEnabled;
            _earlyExitRateCoefficient = settings.EarlyExitRateCoefficient;
            _earlyExitSolutionsDistance = settings.EarlyExitSolutionsDistance;

            // Stages:
            // 1: Perform Color quantization to the tomodachi life pallete
            // 2: Split colors into distinct ColorLayers/passes (undecided on which)
            // 3: Find uniform areas of the same color for each brush size, ensuring to avoid ones already covered by a larger stamp.
            // 4: Fine detail pass for everything else, effectively subtracting from the colorpasses the stamps and then filling in those remaining
            // pixels. TSP-like optimization should be done here (alternative to snaking)

            // Other things: Color Pass Order Optimizations for both stamp pass and fine detail pass to minimize
            // travel distance. Need to look at the ai-slop version to try and figure out how that works there.

            // Also we need to pass in the quantization method and dithering settings as arguments.

            if (!string.IsNullOrEmpty(settings.DenoiserName))
            {
                image = ImageDenoiser.DenoiseImage(image, settings.DenoiserName);
            }

            // Quantized Map is a 2D array of PaletteColours.
            var quantizedMap = _palette.QuantizeImage(image, settings.QuantizerSettings);

            // First off we are just putting all the individual details into the fine detail pass,
            // following passes will start to remove from that and add to the stamp passes.
            // TODO: This doesnt really make too much sense to be in the palette class... Maybe move here?
            var layers = ColourPalette.BuildFineLayers(quantizedMap);

            if (settings.ReverseColourOrder)
            {
                layers.Reverse();
                _log("Reversed colour layer order");
            }

            // If we're a full size 256x256 image, or the user just asks for it, we'll home to 0,0 on the canvas automatically.
            if (settings.HomeToTopLeft)
            {
                _log("Homing to top left");
                _toolbar.HomeCanvasToTopLeft(_realOutput);
                // Homing puts the physical cursor at (0, 0); track that.
                _cursorX = 0;
                _cursorY = 0;
            }
            else
            {
                // No homing: the physical cursor is wherever the caller left it.
                // The single-image flow puts it at (0, 0); a chained drawing
                // starts centered on a fresh canvas (CursorStart = per-type
                // center offset). Never home by overshooting: the cursor can be
                // moved OFF the canvas and then can't draw.
                _cursorX = CursorStartX;
                _cursorY = CursorStartY;
            }

            // If the image is 256x256 and has no transparent pixels at all we can use the bucket tool
            // for the most prevelant colour to save time.
            // This is done before the large brush detection to avoid needing to run stuff to count the large brush stuff to find the
            // biggest.
            PaletteColour? bucketColour = null;

            // This is stable enough to run unconditionally since it is just a one off bucket use that
            // doesnt even move the cursor. The switch 1 gets paranoia mode for it, since we have no idea
            // how laggy it is going to be and eating a couple of extra seconds once is nothing next to
            // the minutes this saves.
            // The dynamic bucket fill on the other hand is prone to desyncs even on switch 2, thus is classified as experimental.
            bool bucketParanoia = _switchVersion == SwitchVersion.Switch1;

            if (image.Width == 256 && image.Height == 256)
            {
                _log("Seeing if we can use the bucket to save time");
                bool anyTransparent = false;
                foreach (var p in image.Pixels)
                {
                    if (p.Alpha < 128)
                    {
                        anyTransparent = true;
                        break;
                    }
                }

                if (!anyTransparent)
                {
                    bucketColour = layers.MaxBy(l => l.FineDetailPoints.Count)!.Colour;
                    // We need to then remove it from the rest of the drawing so it doesnt draw it now.
                    layers.RemoveAll(l => l.Colour == bucketColour); // is only one but this is easiest.
                    _log(
                        $"\tUsing bucket to fill most prevalent colour: {bucketColour.Value.DisplayName}"
                    );

                    _toolbar.ClearCanvas();

                    // Colour first, then the bucket. Picking the colour with the bucket already selected
                    // means every tap in the palette menu lands in the lag hell, which is exactly what
                    // the dynamic fill goes out of its way to avoid.
                    _palette.SelectColour(bucketColour.Value, 25.0f);
                    _toolbar.SelectBucket(bucketParanoia);
                    _realOutput.Tap(Button.A, bucketParanoia ? 100 : 25, bucketParanoia ? 75 : 25);
                    _realOutput.Delay(bucketParanoia ? 2000 : 1000); // This is probably generous but bucket fill seems to cause a short stutter.

                    // Get off the bucket before we go picking the first layer's colour, otherwise the
                    // whole palette menu is navigated in the lag hell. Costs nothing, the first layer
                    // needs a brush selected anyway. Switch 2 is left alone since it copes fine.
                    if (bucketParanoia)
                        _toolbar.ReselectLastBrush();
                }
                else
                {
                    _log("\tCan't. Image has transparency.");
                }
            }

            bool bucketsAllowed = settings.EnableBucketFills;
            if (bucketsAllowed)
                _log("Bucket fills enabled, will compare both routes per layer.");
            else
                _log("Bucket fills disabled, so not running dynamic bucket fill scan.");

            // Only does anything for the buckets
            // also dont if reverse colour order but tbh that probably needs removed.
            if (bucketsAllowed && !settings.ReverseColourOrder)
            {
                SealOrderLayers(layers, image.Width, image.Height);
                _log("Reordered colour layers to seal borders cheaper");
            }

            double totalInLayerTime = 0.0;

            // Everything we've drawn so far, which is wall the bucket cant escape through. Assumes the
            // canvas started clear like the tutorial says to. The global pre-fill colour deliberately
            // doesnt go in here, since it doesnt really matter.
            var painted = new bool[image.Width, image.Height];

            var totalLayers = layers.Count;
            // 80% divided by total layers.
            int layerNumber = 0;
            foreach (var l in layers)
            {
                // Lowest code-change means to pull this off :p
                cancellationToken.ThrowIfCancellationRequested();
                layerNumber++;

                _palette.SelectColour(l.Colour, 25.0f);

                // Where the cursor and the menus are right now for restoration.
                int entryX = _cursorX;
                int entryY = _cursorY;
                var entryToolbar = _toolbar.Snapshot();

                // Do with buckets, if allowed, if its not allowed this will just figure out the plan anyhow.
                var chosen = BuildLayerPlan(
                    l,
                    image.Width,
                    image.Height,
                    settings,
                    bucketsAllowed,
                    painted,
                    entryX,
                    entryY,
                    entryToolbar
                );

                if (chosen.Clicks > 0) // If we found any bucketetable zones, make sure its actually better.
                {
                    int averageZonePixels = chosen.BucketedPixelCount / chosen.Clicks;

                    if (
                        BucketSkipComparisonEnabled
                        && averageZonePixels >= BucketSkipComparisonAverageZonePixelThreshold
                    )
                    {
                        _log(
                            $"	Bucket zones average {averageZonePixels}px/click ({chosen.BucketedPixelCount}px over {chosen.Clicks} clicks, >= {BucketSkipComparisonAverageZonePixelThreshold}), skipping plain-route comparison"
                        );
                        OnBucketDecision?.Invoke(
                            new BucketRouteDecision(
                                chosen.Clicks,
                                chosen.BucketedPixelCount,
                                true,
                                null,
                                null
                            )
                        );
                    }
                    else
                    {
                        var plain = BuildLayerPlan(
                            l,
                            image.Width,
                            image.Height,
                            settings,
                            false,
                            painted,
                            entryX,
                            entryY,
                            entryToolbar
                        );

                        bool bucketWon = plain.Ms >= chosen.Ms;
                        double marginSeconds = plain.Seconds - chosen.Seconds;

                        _log(
                            $"	Bucket: {chosen.Seconds:F3}s ({chosen.Clicks} clicks, {chosen.BucketedPixelCount}px, {averageZonePixels}px/click) vs plain {plain.Seconds:F3}s -> {(bucketWon ? "bucket" : "plain")} (saving {marginSeconds:F2}s)"
                        );
                        OnBucketDecision?.Invoke(
                            new BucketRouteDecision(
                                chosen.Clicks,
                                chosen.BucketedPixelCount,
                                false,
                                bucketWon,
                                marginSeconds
                            )
                        );

                        // Paranoia navigation mode makes each click cost about 5s of menu BS
                        // so if the plain route is faster, just do that.
                        if (!bucketWon)
                            chosen = plain;
                    }
                }

                chosen.Sink.ReplayTo(_realOutput);
                _cursorX = chosen.EndX;
                _cursorY = chosen.EndY;
                _toolbar.Restore(chosen.EndToolbar);
                totalInLayerTime += chosen.Seconds;

                // Its on the canvas now. (l is the original, BuildLayerPlan only ever mmodifies a Clone)
                foreach (var p in l.FineDetailPoints)
                    painted[p.X, p.Y] = true;

                _log(
                    $"[{layerNumber}/{totalLayers}] {l.Colour.DisplayName}: {chosen.Summary} -> {chosen.Seconds:F3}s"
                );
            }

            _log($"Done routing!");
        }

        /// <summary>
        /// A whole layer's worth of inputs, already solved and timed, waiting to be replayed.
        /// Also carries the state the drawer needs to be left in afterwards, since a dry run
        /// moves the cursor and the menus about.
        /// </summary>
        private sealed record LayerPlan(
            TimingSink Sink,
            int EndX,
            int EndY,
            CanvasToolbar.ToolbarState EndToolbar,
            int Clicks,
            int BucketedPixelCount,
            string Summary
        )
        {
            public double Ms => Sink.TotalMilliseconds;

            public double Seconds => Sink.TotalMilliseconds / 1000.0;
        }

        /// <summary>
        /// Solves and times a full layer without touching the real output, so two of them can be
        /// raced against each other. The bucket clicks get emitted properly rather than being
        /// costed by hand, so the paranoia faffing prices itself and stays right if the delays move.
        /// </summary>
        private LayerPlan BuildLayerPlan(
            ColourLayer solid,
            int width,
            int height,
            DrawImageSettings settings,
            bool useBuckets,
            bool[,] painted,
            int entryX,
            int entryY,
            CanvasToolbar.ToolbarState entryToolbar
        )
        {
            _cursorX = entryX;
            _cursorY = entryY;
            _toolbar.Restore(entryToolbar);

            var l = solid.Clone();

            int preBucketFineDetailCount = l.FineDetailPoints.Count;
            int clicks = useBuckets
                ? DetectBucketZones(l, width, height, painted, settings.MinBucketZoneSize)
                : 0;
            int bucketedPixelCount = useBuckets
                ? preBucketFineDetailCount - l.FineDetailPoints.Count
                : 0;

            if (!settings.DisableLargeBrush)
                DetectUniformAreas(l, width, height, quiet: true);

            // Bucket anchor: the click this layer's outline should end next
            // to. Dec 13 2026: the chain's outline ended at (126,142), 140
            // moves from the click at (0,2), and the game drops inputs on
            // that cross-canvas run, so the bucket never fires. The single
            // homes to top-left first, so its outline ends adjacent to the
            // click. Pick the click nearest the outline; the stamp and
            // fine-detail routes are then constrained to end at the route
            // point nearest that click (see PerformTSP endNear), so the
            // pre-click travel is a handful of moves. The click point itself
            // is NOT moved: (0,2) is proven to fill on hardware.
            // Computed after DetectUniformAreas, so the anchor is measured
            // against the final outline/stamp points. Null when the layer
            // has no outline at all (pure bucket layer) — then the click
            // TSP already starts at the click nearest the cursor.
            CanvasPoint? bucketAnchor = null;
            if (clicks > 0)
            {
                var routePoints = l.FineDetailPoints.ToList();
                if (l.StampsBySize is not null)
                    foreach (var stampCenters in l.StampsBySize.Values)
                        routePoints.AddRange(stampCenters);

                if (routePoints.Count > 0)
                {
                    int bestDist = int.MaxValue;
                    foreach (var c in l.BucketClicks)
                    {
                        int d = NearestPointDistance(c, routePoints);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bucketAnchor = c;
                        }
                    }
                }
            }

            var sink = new TimingSink();
            var summary = new List<string>();

            // STAMPS
            if (l.StampsBySize?.Count > 0)
            {
                foreach (var sbs in l.StampsBySize)
                {
                    if (sbs.Value.Count == 0)
                        continue;
                    int brushSize = sbs.Key;

                    _toolbar.SelectBrush(sink, brushSize);

                    var dumbRoute = new List<CanvasPoint>(sbs.Value);
                    var pointCount = dumbRoute.Count;
                    float tspTime = 0.5f;
                    if (pointCount > 200)
                        tspTime = 1.5f;
                    else if (pointCount > 100)
                        tspTime = 1.0f;
                    var optimizedRoute = PerformTSP(dumbRoute, tspTime, bucketAnchor); // half a sec per stamp size per colour is prob reasonable?

                    foreach (var point in optimizedRoute)
                    {
                        NavigateTo(sink, point);
                        DrawTap(sink, Button.A);
                    }

                    summary.Add($"{pointCount}x{brushSize}^2");
                }
            }
            // END STAMPS.

            // ============= Fine details
            if (l.FineDetailPoints.Count > 0)
            {
                _toolbar.SelectBrush(sink, 1); // no-op if already selected.

                // Dry run both to get timing, TimingSink stores
                // the outputs and time taken so it can be replayed without needing to rerun
                // the tsp solve or snake logic (snake logic is compartively short but it also replays)
                int savedX = _cursorX;
                int savedY = _cursorY;

                // The snake's end can't be constrained to the bucket click
                // without a rewrite, so bucket-filled layers always use the
                // endpoint-constrained TSP above. The snake only wins the
                // race when it is faster; a short pre-click travel matters
                // more than those seconds.
                var snakeSink = new TimingSink();
                int afterSnakeX = savedX;
                int afterSnakeY = savedY;
                if (clicks == 0)
                {
                    FineDetailSnake(snakeSink, l);

                    afterSnakeX = _cursorX;
                    afterSnakeY = _cursorY;

                    _cursorX = savedX;
                    _cursorY = savedY;
                }

                var tspSink = new TimingSink();
                FineDetailTsp(tspSink, l, settings.TSPTimeLimit, bucketAnchor);

                bool tspHasSolution = tspSink.TotalMilliseconds > 0;
                bool usedSnake =
                    clicks == 0
                    && (!tspHasSolution || snakeSink.TotalMilliseconds <= tspSink.TotalMilliseconds);
                if (usedSnake)
                {
                    snakeSink.ReplayTo(sink);
                    _cursorX = afterSnakeX;
                    _cursorY = afterSnakeY;
                }
                else
                {
                    tspSink.ReplayTo(sink);
                }

                summary.Add($"{l.FineDetailPoints.Count} pts via {(usedSnake ? "snake" : "tsp")}");
            }

            // Bucket clicks. (The bucket outlines are merged into FineDetailPoints)
            if (clicks > 0)
            {
                var bucketClickRouteTimeout = l.BucketClicks.Count > 50 ? 0.5f : 0.25f;
                var optimizedBucketClickRoute = PerformTSP(
                    l.BucketClicks.ToList(),
                    bucketClickRouteTimeout
                );

                foreach (var click in optimizedBucketClickRoute)
                {
                    // Just having the bucket tool selected causes lag, particularly on the Switch 1, but still even on the Switch 2 as well
                    // as it seems like for some reason the game is doing a full flood fill behind the scene regardless of whether you are clicking or not.
                    // Atleast thats my theory, as such we have to navigate to the point without a bucket, then select the bucket, click, then deselect.
                    // and whenever we have the bucket selected we need to be insanely generous with our button presses because we do not know
                    // how laggy the game is or is not.
                    NavigateTo(sink, click);
                    _toolbar.SelectBucket(sink); // waits after selection
                    // enter paranoia mode.
                    (sink as ISwitchOutput).Tap(Button.A, 100, 75);
                    // Not a token pause: the game is still running the flood
                    // fill behind this click — switching back to the pen too
                    // soon desyncs the tool state (see
                    // CanvasToolbar.BucketClickToPenDelayMs).
                    sink.Delay(CanvasToolbar.BucketClickToPenDelayMs(_switchVersion));
                    _toolbar.ReselectLastBrush(sink, paranoid: true); // Going back to a regular brush clears us from the lag hell.
                }

                summary.Add($"{clicks} bucket clicks");
            }

            return new LayerPlan(
                sink,
                _cursorX,
                _cursorY,
                _toolbar.Snapshot(),
                clicks,
                bucketedPixelCount,
                summary.Count > 0 ? string.Join(", ", summary) : "nothing to draw"
            );
        }

        private static readonly int[] LargeBrushSizes = [27, 19, 13, 7, 3];

        // Various thresholds for eviction, based on image size.
        // Because generally travel distances are smaller for smaller images so its less of a burden
        // to draw a few more stamps.

        private static readonly int[] LargeBrushEvictionThreshold_200 = [1, 1, 3, 12, 24];
        private static readonly int[] LargeBrushEvictionThreshold_128 = [1, 1, 2, 7, 12];
        private static readonly int[] LargeBrushEvictionThreshold_64OrLess = [1, 1, 1, 3, 6];

        /// <summary>Indicates whether a set of brushes should be evicted based on image size, brush size, and count of them.</summary>
        /// <param name="width">Image width in pixels</param>
        /// <param name="height">Image height in pixels</param>
        /// <param name="size">Size of brush in pixels, squared. Mapped through <see cref="LargeBrushSizes"/></param>
        /// <param name="count">Number of instances of that brush size</param>
        /// <returns></returns>
        private static bool ShouldEvictBrushes(int width, int height, int size, int count)
        {
            int pixelCount = width * height;
            int index = Array.IndexOf(LargeBrushSizes, size);

            if (pixelCount <= 64 * 64)
                return count < LargeBrushEvictionThreshold_64OrLess[index];
            else if (pixelCount <= 128 * 128)
                return count < LargeBrushEvictionThreshold_128[index];
            else
                return count < LargeBrushEvictionThreshold_200[index];
        }

        /// <summary>
        /// Works out what order to draw the layers in. Whichever of two touching layers goes first has
        /// to pen its own side of the border, the second one gets that border for free as a wall, and
        /// the two sides arent the same length (think inner vs outer rim of a ring). So put the cheap
        /// side first. Only used with buckets.
        /// </summary>
        private static void SealOrderLayers(List<ColourLayer> layers, int width, int height)
        {
            int n = layers.Count;

            var owner = new int[width, height];
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
                owner[x, y] = -1;

            for (int i = 0; i < n; i++)
                foreach (var p in layers[i].FineDetailPoints)
                    owner[p.X, p.Y] = i;

            // adj[a,b] is how many of a's pixels touch b, ie the bill a gets for going first.
            var adj = new int[n, n];

            // direct neighbours only, same as the bucket.
            int[] dx = { 0, 0, -1, 1 };
            int[] dy = { -1, 1, 0, 0 };
            Span<int> seen = stackalloc int[4];

            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    int a = owner[x, y];
                    if (a < 0)
                        continue;

                    int seenCount = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        int tx = x + dx[i];
                        int ty = y + dy[i];
                        if (tx < 0 || tx >= width || ty < 0 || ty >= height)
                            continue;

                        int b = owner[tx, ty];
                        if (b < 0 || b == a)
                            continue;

                        // a pixel touching the same layer twice is still just the one pixel to draw.
                        if (seen[..seenCount].Contains(b))
                            continue;

                        seen[seenCount++] = b;
                        adj[a, b]++;
                    }
                }
            }

            // Fill it back to front. Whatever we put last makes everything still unplaced pay for its
            // border against it, so each round just shove whichever is cheapest to the back.
            // Greedy, but theres only ever a handful of layers so its not worth being clever.
            var order = new List<ColourLayer>(n);
            var placed = new bool[n];

            for (int slot = 0; slot < n; slot++)
            {
                int best = 0;
                int bestCost = int.MaxValue;

                for (int i = 0; i < n; i++)
                {
                    if (placed[i])
                        continue;

                    int cost = 0;
                    for (int j = 0; j < n; j++)
                        if (j != i && !placed[j])
                            cost += adj[j, i];

                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        best = i;
                    }
                }

                placed[best] = true;
                order.Add(layers[best]);
            }

            order.Reverse();
            layers.Clear();
            layers.AddRange(order);
        }

        /// <param name="painted">What earlier layers already drew, the fill cant escape through it.</param>
        public static int DetectBucketZones(
            ColourLayer l,
            int width,
            int height,
            bool[,] painted,
            int minZoneSize = 36
        )
        {
            var workingSet = new bool[width, height];

            var outlinePixels = new List<CanvasPoint>();
            var interiorPixels = new bool[width, height];

            // used for testing neighbours.
            // the bucket fill in tomodachi life only works on direct neighbours, not diagonals.
            int[] dx = { 0, 0, -1, 1 };
            int[] dy = { -1, 1, 0, 0 };

            foreach (var p in l.FineDetailPoints)
                workingSet[p.X, p.Y] = true;

            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    if (!workingSet[x, y])
                        continue;

                    bool isOutlinePixel = false;

                    // check up/down/left/right
                    for (int i = 0; i < 4; i++)
                    {
                        int tx = x + dx[i];
                        int ty = y + dy[i];

                        // handle edges as outline pixels, unless we know for certain the edge is the
                        // real 256x256 canvas wall the fill couldn't escape through anyway. Only trust
                        // that when width/height say this image *is* the full canvas - for anything
                        // smaller we don't actually know where on the canvas it sits, so play it safe.
                        if (tx < 0 || tx >= width || ty < 0 || ty >= height)
                        {
                            if (!(width == 256 && height == 256))
                            {
                                isOutlinePixel = true;
                                break;
                            }

                            continue;
                        }

                        // only outline against stuff the fill could actually escape into, an earlier
                        // layer is already a wall so putting ours right next to it does nothing.
                        if (!workingSet[tx, ty] && !painted[tx, ty])
                        {
                            isOutlinePixel = true;
                            break;
                        }
                    }

                    if (isOutlinePixel)
                        outlinePixels.Add(new CanvasPoint(x, y));
                    else
                        interiorPixels[x, y] = true;
                }
            }

            var bucketClicks = new List<CanvasPoint>();
            var visited = new bool[width, height];

            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    if (interiorPixels[x, y] && !visited[x, y])
                    {
                        // new zone
                        var currentZone = new List<CanvasPoint>();
                        var q = new Queue<CanvasPoint>();

                        var startNode = new CanvasPoint(x, y);
                        q.Enqueue(startNode);
                        visited[x, y] = true;

                        while (q.Count > 0)
                        {
                            var current = q.Dequeue();
                            currentZone.Add(current);

                            // same dealio
                            for (int i = 0; i < 4; i++)
                            {
                                int tx = current.X + dx[i];
                                int ty = current.Y + dy[i];

                                if (
                                    tx >= 0
                                    && tx < width
                                    && ty >= 0
                                    && ty < height
                                    && interiorPixels[tx, ty]
                                    && !visited[tx, ty]
                                )
                                {
                                    visited[tx, ty] = true;
                                    q.Enqueue(new CanvasPoint(tx, ty));
                                }
                            }
                        }

                        // Reject uselessly small ones.
                        if (currentZone.Count >= minZoneSize)
                        {
                            // Click the zone's deepest point, not the first
                            // pixel found scanning x-then-y (see PickBucketClick).
                            bucketClicks.Add(PickBucketClick(currentZone));
                        }
                        else
                        {
                            outlinePixels.AddRange(currentZone);
                        }
                    }
                }
            }

            // outlinePixels also contains the rejects by the end, bit misleading.
            l.FineDetailPoints.Clear();
            l.FineDetailPoints.UnionWith(outlinePixels);

            l.BucketClicks = new HashSet<CanvasPoint>(bucketClicks);

            return l.BucketClicks.Count;
        }

        /// <summary>
        /// Picks the most drift-forgiving click point for a bucket zone: the
        /// zone pixel farthest (Chebyshev distance) from any pixel outside the
        /// zone — the deepest point of the fillable area. The old code took
        /// the first pixel found scanning x-then-y, which is the zone's
        /// extreme corner: for the X test image that is (0,2), with ZERO
        /// drift tolerance up or left (one cell of grounding error, or a
        /// single dropped D-pad move during the ~1000-move outline, puts the
        /// click on the outline — an invisible no-op, since the bucket then
        /// fills the already-black outline loop — or off-canvas). The single
        /// still works at (0,2) only because it homes to the real corner
        /// first; the chain grounds at the assumed center (129,129), whose
        /// ±1 uncertainty Bray's measurement cannot rule out. The deepest
        /// point tolerates ~a dozen cells of drift in any direction (depth
        /// 13 for the X), so the exact center value stops mattering for the
        /// fill. Deterministic: ties break toward the zone centroid.
        /// </summary>
        private static CanvasPoint PickBucketClick(List<CanvasPoint> zone)
        {
            var inZone = new HashSet<CanvasPoint>(zone);

            // Chebyshev distance transform: boundary pixels (an 8-neighbour
            // outside the zone) are depth 1; BFS inward.
            var dist = new Dictionary<CanvasPoint, int>(zone.Count);
            var queue = new Queue<CanvasPoint>();
            foreach (var p in zone)
            {
                bool boundary = false;
                for (int dx = -1; dx <= 1 && !boundary; dx++)
                    for (int dy = -1; dy <= 1 && !boundary; dy++)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        if (!inZone.Contains(new CanvasPoint(p.X + dx, p.Y + dy)))
                            boundary = true;
                    }
                if (boundary)
                {
                    dist[p] = 1;
                    queue.Enqueue(p);
                }
            }

            // A zone with no boundary cannot happen for a finite zone, but
            // fall back to the first pixel rather than crashing.
            if (queue.Count == 0)
                return zone[0];

            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        var n = new CanvasPoint(c.X + dx, c.Y + dy);
                        if (!inZone.Contains(n) || dist.ContainsKey(n))
                            continue;
                        dist[n] = dist[c] + 1;
                        queue.Enqueue(n);
                    }
            }

            double cx = zone.Average(p => (double)p.X);
            double cy = zone.Average(p => (double)p.Y);
            CanvasPoint best = zone[0];
            int bestD = -1;
            foreach (var p in zone)
            {
                int d = dist[p];
                if (d > bestD)
                {
                    bestD = d;
                    best = p;
                }
                else if (d == bestD)
                {
                    double cur = Math.Max(Math.Abs(p.X - cx), Math.Abs(p.Y - cy));
                    double bestCur = Math.Max(Math.Abs(best.X - cx), Math.Abs(best.Y - cy));
                    if (cur < bestCur)
                        best = p;
                }
            }
            return best;
        }

        /// <summary>Takes in a ColourLayer and detects large areas that can be better drawn with stamps.</summary>
        /// <param name="l"></param>
        /// <param name="quiet">Shush the logging. We run this twice per layer while comparing routes.</param>
        public void DetectUniformAreas(ColourLayer l, int width, int height, bool quiet = false)
        {
            // NOTES:
            // 3x3 Brushes seem to be past the point of diminishing returns,
            // will probably dump those unless there a good number of them?
            // TODO: That ^

            // need to build a more useful 2d array for scanning since l.FineDetailPoints is uh well, just a hashset of points.
            var points = new bool[width, height];
            foreach (var p in l.FineDetailPoints)
                points[p.X, p.Y] = true;

            // So:
            // When we find a good stampable area, we need to remove it from consideration (from the bool[,] array)
            // and also remove those points from the fine detail pass.

            l.StampsBySize = [];

            if (!quiet)
                _log($"Scanning {l.Colour.DisplayName} for large brush");

            foreach (var brushSize in LargeBrushSizes)
            {
                int half = brushSize / 2; // rounds down. which is fine.
                // TODO: Pickup from here.
                var largeBrushPoints = new List<CanvasPoint>();
                for (int x = half; x < width - half; x++)
                {
                    for (int y = half; y < height - half; y++)
                    {
                        var isUniform = IsUniformArea(points, x, y, brushSize);
                        if (isUniform)
                        {
                            largeBrushPoints.Add(new CanvasPoint(x, y));
                            // Remove it from FineDetail and our consideration map (points)
                            ClearStampArea(points, l.FineDetailPoints, x, y, brushSize);
                            // continue onwards to find more points :3
                        }
                    }
                }

                if (largeBrushPoints.Count == 0)
                    continue;

                // Evict lone stamps or small amounts of them
                if (ShouldEvictBrushes(width, height, brushSize, largeBrushPoints.Count))
                {
                    if (!quiet)
                        _log(
                            $"\tEVICTED {largeBrushPoints.Count} areas for size {brushSize}^2 because too few."
                        );
                    // un-clear the area.
                    foreach (var p in largeBrushPoints)
                    {
                        RefillStampArea(points, l.FineDetailPoints, p.X, p.Y, brushSize);
                    }
                    continue;
                }

                l.StampsBySize[brushSize] = largeBrushPoints;
                if (!quiet)
                    _log($"\tFOUND {largeBrushPoints.Count} areas for size {brushSize}^2");
            }
        }

        private static bool IsUniformArea(bool[,] map, int cx, int cy, int brushSize)
        {
            int half = brushSize / 2; // rounds down.
            for (int dy = -half; dy <= half; dy++)
            for (int dx = -half; dx <= half; dx++)
                if (!map[cx + dx, cy + dy])
                    return false;

            return true;
        }

        private static void ClearStampArea(
            bool[,] map,
            HashSet<CanvasPoint> points,
            int cx,
            int cy,
            int brushSize
        )
        {
            int half = brushSize / 2;
            for (int dy = -half; dy <= half; dy++)
            {
                for (int dx = -half; dx <= half; dx++)
                {
                    points.Remove(new CanvasPoint(cx + dx, cy + dy));
                    map[cx + dx, cy + dy] = false;
                }
            }
        }

        private static void RefillStampArea(
            bool[,] map,
            HashSet<CanvasPoint> points,
            int cx,
            int cy,
            int brushSize
        )
        {
            int half = brushSize / 2;
            for (int dy = -half; dy <= half; dy++)
            {
                for (int dx = -half; dx <= half; dx++)
                {
                    points.Add(new CanvasPoint(cx + dx, cy + dy));
                    map[cx + dx, cy + dy] = true;
                }
            }
        }

        private void FineDetailSnake(ISwitchOutput output, ColourLayer l)
        {
            // find the nearest edge.
            int topLeft = MeasureDistanceToFromCurrent(l.Extents.MinX, l.Extents.MinY);
            int topRight = MeasureDistanceToFromCurrent(l.Extents.MaxX, l.Extents.MinY);
            int bottomLeft = MeasureDistanceToFromCurrent(l.Extents.MinX, l.Extents.MaxY);
            int bottomRight = MeasureDistanceToFromCurrent(l.Extents.MaxX, l.Extents.MaxY);

            int bestDist = Math.Min(Math.Min(topLeft, topRight), Math.Min(bottomLeft, bottomRight));

            bool goingDown = false;
            bool goingRight = false;

            // todo: probably a cleaner way to match.
            if (topLeft == bestDist)
            {
                NavigateTo(output, l.Extents.MinX, l.Extents.MinY);
                goingRight = true;
                goingDown = true;
            }
            else if (topRight == bestDist)
            {
                NavigateTo(output, l.Extents.MaxX, l.Extents.MinY);
                goingRight = false;
                goingDown = true;
            }
            else if (bottomLeft == bestDist)
            {
                NavigateTo(output, l.Extents.MinX, l.Extents.MaxY);
                goingRight = true;
                goingDown = false;
            }
            else // br
            {
                NavigateTo(output, l.Extents.MaxX, l.Extents.MaxY);
                goingRight = false;
                goingDown = false;
            }

            // <TODO: MILD AI SLOP, REVIEW!!!!
            int startY = goingDown ? l.Extents.MinY : l.Extents.MaxY;
            int endY = goingDown ? l.Extents.MaxY : l.Extents.MinY;
            int yStep = goingDown ? 1 : -1;

            for (int y = startY; goingDown ? y <= endY : y >= endY; y += yStep)
            {
                if (!l.FineDetailPoints.Any(p => p.Y == y))
                {
                    // If theres literally nothing remaining then we dont even bother going up or down
                    // in the event that doing so would get us further from the next point, it also just wastes
                    // up/down inputs
                    var isThereAnyAtAllLeft = l.FineDetailPoints.Any(p =>
                        goingDown ? p.Y > y : p.Y < y
                    );
                    if (y != endY && isThereAnyAtAllLeft)
                    {
                        if (goingDown)
                        {
                            DrawTap(output, DPad.DOWN);
                            _cursorY++;
                        }
                        else
                        {
                            DrawTap(output, DPad.UP);
                            _cursorY--;
                        }
                    }
                    // If there is !isThereAnyAtAllLeft we are just done.
                    continue;
                }

                // everything for the for loop
                // only goes left/right to the extents of the layer (TODO: Do just for the row! Would need to NavigateTo for first on next row tho)
                // and goes the correct direction, which is only flipped when we actually do a row.
                //int startX = goingRight ? l.Extents.MinX : l.Extents.MaxX;
                //int endX = goingRight ? l.Extents.MaxX : l.Extents.MinX;

                int startX,
                    endX;
                if (goingRight)
                {
                    startX = l.FineDetailPoints.Where(p => p.Y == y).Min(p => p.X);
                    endX = l.FineDetailPoints.Where(p => p.Y == y).Max(p => p.X);
                }
                else
                {
                    startX = l.FineDetailPoints.Where(p => p.Y == y).Max(p => p.X);
                    endX = l.FineDetailPoints.Where(p => p.Y == y).Min(p => p.X);
                }

                int xStep = goingRight ? 1 : -1;
                bool holdingA = false;

                // since our x extents change each y layer, need to NavigateTo the start point
                var firstPoint = new CanvasPoint(startX, y);
                NavigateTo(output, firstPoint);

                for (int x = startX; goingRight ? x <= endX : x >= endX; x += xStep)
                {
                    bool isCurrentPoint = l.FineDetailPoints.Contains(new CanvasPoint(x, y));
                    if (isCurrentPoint && !holdingA)
                    {
                        output.Press(Button.A);
                        output.Delay(DrawTapHoldMs);
                        holdingA = true;
                    }

                    if (x == endX)
                    {
                        if (holdingA)
                        {
                            output.Release(Button.A);
                            output.Delay(DrawTapReleaseMs);
                            holdingA = false;
                        }
                        break;
                    }

                    bool isNextPoint = l.FineDetailPoints.Contains(new CanvasPoint(x + xStep, y));
                    if (holdingA && !isNextPoint)
                    {
                        output.Release(Button.A);
                        output.Delay(DrawTapReleaseMs);
                        holdingA = false;
                    }

                    if (goingRight)
                    {
                        DrawTap(output, DPad.RIGHT);
                        _cursorX++;
                    }
                    else
                    {
                        DrawTap(output, DPad.LEFT);
                        _cursorX--;
                    }
                }

                goingRight = !goingRight;

                if (y != endY)
                {
                    if (goingDown)
                    {
                        DrawTap(output, DPad.DOWN);
                        _cursorY++;
                    }
                    else
                    {
                        DrawTap(output, DPad.UP);
                        _cursorY--;
                    }
                }
            }
        }

        // TSP with Google.OrTools nuget package
        // https://developers.google.com/optimization/routing/tsp#c_1
        // It is possible for it to NOT find a solution.
        // <param name="endNear">Optional anchor the route must end next to (see
        // PerformTSP): bucket-filled layers pass their bucket click so the
        // outline ends adjacent to the click.</param>
        private void FineDetailTsp(
            ISwitchOutput output,
            ColourLayer l,
            float timeLimitSeconds,
            CanvasPoint? endNear = null
        )
        {
            // Find start point, this logic will need adjusted in time
            // when we eventually reorder layers to be the most optimal.

            var pointsList = l.FineDetailPoints.ToList();

            var optimizedRoute = PerformTSP(pointsList, timeLimitSeconds, endNear);

            // Coverage guarantee (Dec 13 2026): the TSP route has been observed
            // to omit outline points. For the red X it dropped (127,114),
            // (254,0) and (255,1); the (127,114) hole alone let the bucket
            // fill leak out of the bars into the top triangle (25,284px filled
            // instead of 12,170). A 1px hole in the outline is enough for the
            // fill to escape, so every fine-detail point must be drawn. Any
            // point the route missed is appended; the loop below draws it as
            // an isolated tap (or as a run continuation when adjacent to the
            // route end). This costs a few extra moves and may move the route
            // end away from endNear, which only lengthens the pre-click travel
            // slightly — a sealed outline matters more.
            var routeSet = new HashSet<CanvasPoint>(optimizedRoute);
            var missing = pointsList.Where(p => !routeSet.Contains(p)).ToList();
            if (missing.Count > 0)
            {
                _log(
                    $"\tTSP route omitted {missing.Count}/{pointsList.Count} outline pts; appending: "
                        + string.Join(", ", missing)
                );
                optimizedRoute.AddRange(missing);
            }

            // Navigate through the optimised route.
            // A is held across consecutive points that are exactly 1 step apart (Chebyshev == 1).
            // For isolated points (no adjacent neighbour) a plain Tap is used.
            bool isAHeld = false;
            for (int idx = 0; idx < optimizedRoute.Count; idx++)
            {
                var point = optimizedRoute[idx];
                NavigateTo(output, point);

                bool nextIsAdjacent =
                    idx + 1 < optimizedRoute.Count
                    && Math.Max(
                        Math.Abs(optimizedRoute[idx + 1].X - point.X),
                        Math.Abs(optimizedRoute[idx + 1].Y - point.Y)
                    ) == 1;

                if (isAHeld)
                {
                    // We arrived here via a 1-step NavigateTo with A held, which painted this cell.
                    if (!nextIsAdjacent)
                    {
                        output.Release(Button.A);
                        output.Delay(DrawTapReleaseMs);
                        isAHeld = false;
                    }
                    // else: next is also adjacent, keep holding
                }
                else if (nextIsAdjacent)
                {
                    // Start of an adjacent run - press and hold.
                    output.Press(Button.A);
                    output.Delay(DrawTapHoldMs);
                    isAHeld = true;
                }
                else
                {
                    // Isolated point - plain tap, no hold.
                    DrawTap(output, Button.A);
                }
            }
        }

        private void NavigateTo(ISwitchOutput output, CanvasPoint p) =>
            NavigateTo(output, p.X, p.Y);

        private void NavigateTo(ISwitchOutput output, int targetX, int targetY)
        {
            // Diaganols.
            while (_cursorX != targetX && _cursorY != targetY)
            {
                var dir = (_cursorX < targetX, _cursorY < targetY) switch
                {
                    (true, true) => DPad.DOWNRIGHT,
                    (true, false) => DPad.UPRIGHT,
                    (false, true) => DPad.DOWNLEFT,
                    (false, false) => DPad.UPLEFT,
                };

                DrawTap(output, dir);
                _cursorX += _cursorX < targetX ? 1 : -1;
                _cursorY += _cursorY < targetY ? 1 : -1;
            }

            // Finish off remainder.
            NavigateX(output, targetX);
            NavigateY(output, targetY);
        }

        private void NavigateX(ISwitchOutput output, int targetX)
        {
            while (_cursorX < targetX)
            {
                DrawTap(output, DPad.RIGHT);
                _cursorX++;
            }

            while (_cursorX > targetX)
            {
                DrawTap(output, DPad.LEFT);
                _cursorX--;
            }
        }

        private void NavigateY(ISwitchOutput output, int targetY)
        {
            while (_cursorY < targetY)
            {
                DrawTap(output, DPad.DOWN);
                _cursorY++;
            }

            while (_cursorY > targetY)
            {
                DrawTap(output, DPad.UP);
                _cursorY--;
            }
        }

        /// <summary>
        /// Calculates the number of button inputs to navigate to a point, without any A presses.
        /// <para>This is just the longest distance on axis since diagonal inputs negate any loss</para>
        /// </summary>
        /// <returns>Distance in button presses</returns>
        private int MeasureDistanceToFromCurrent(int targetX, int targetY)
        {
            return Math.Max(Math.Abs(_cursorX - targetX), Math.Abs(_cursorY - targetY));
        }

        /// <summary>Chebyshev distance from a point to the nearest point in a set
        /// (int.MaxValue when the set is empty). Used to pick the bucket click
        /// nearest the outline — see BuildLayerPlan's bucket anchor.</summary>
        private static int NearestPointDistance(CanvasPoint p, List<CanvasPoint> points)
        {
            int best = int.MaxValue;
            foreach (var q in points)
            {
                int d = Math.Max(Math.Abs(p.X - q.X), Math.Abs(p.Y - q.Y));
                if (d < best)
                {
                    best = d;
                    if (best == 0)
                        break;
                }
            }
            return best;
        }

        public void ConnectAndConfirmController()
        {
            _realOutput.Tap(Button.A, 100, 50);
            _realOutput.Delay(1750); // raised from 1000ms to 1750 for switch 1
            _realOutput.Tap(Button.A, 500, 50);
            _realOutput.Delay(750); // raised from 500ms to 750ms for switch 1
            _realOutput.Tap(Button.A, 750, 50);
            _realOutput.Delay(2000); // raised from 1500 to 2000 for switch 1
        }
    }
}
