using System.Diagnostics;
using Google.OrTools.ConstraintSolver;
using TomodachiDrawer.Core.Models;

namespace TomodachiDrawer.Core
{
    // All TSP routing logic, recommended values, and fallbacks and shortcuts.
    public partial class CanvasDrawer
    {
        private const int ExactMaxPoints = 16;

        // Early-exit (improvement limit) tuning. See PerformTSP.
        // Testing seemed to suggest this provided atleast some improvements, not for all image sizes or point counts.
        // I genuinely have no idea what these numbers mean.
        private const double EarlyExitRateCoefficient = 0.05;
        private const int EarlyExitSolutionsDistance = 10;

        public static float GetRecommendedTSPSolveTime(int width, int height)
        {
            const int squared64 = 64 * 64;
            const int squared128 = 128 * 128;
            const int squared192 = 192 * 192;
            const int squared256 = 256 * 256;

            int pixels = width * height;
            if (pixels <= squared64)
                return 1.0f;
            else if (pixels <= squared128)
                return 3.0f;
            else if (pixels <= squared192)
                return 4.0f;
            else if (pixels <= squared256)
                return 5.0f;
            else
            {
                return 5.0f; // should never reach here...
            }
        }

        // common distance function.
        private static int Chebyshev(CanvasPoint a, CanvasPoint b) =>
            Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        /// <summary>Index of the point nearest the current cursor, used as the route start.</summary>
        private int NearestIndexToCursor(CanvasPoint[] points)
        {
            int best = 0;
            var bestDist = MeasureDistanceToFromCurrent(points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; i++)
            {
                var d = MeasureDistanceToFromCurrent(points[i].X, points[i].Y);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>Index of the point nearest (tx, ty), optionally excluding one
        /// index. Chebyshev distance, same as the router's cost metric.</summary>
        private static int IndexNearestTo(CanvasPoint[] points, int tx, int ty, int exclude = -1)
        {
            int best = -1;
            int bestDist = int.MaxValue;
            for (int i = 0; i < points.Length; i++)
            {
                if (i == exclude)
                    continue;
                int d = Math.Max(Math.Abs(points[i].X - tx), Math.Abs(points[i].Y - ty));
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            return best;
        }

        // Held Karp TSP solver.
        // This is for brute-force-ish solving low point count things 100% optimally, really quickly.
        // as opposed to dealing with the N! problem.
        // https://rosettacode.org/wiki/Held%E2%80%93Karp_algorithm#C# (GNU Free Document License 1.3)
        // <param name="endIndex">Optional index into <paramref name="points"/> the route must
        // end at (the DP already prices every end, so forcing one is free). -1 keeps the
        // cheapest end. Used for bucket-filled layers: end at the outline point nearest
        // the bucket click, so the pre-click travel is a handful of moves.</param>
        private List<CanvasPoint> HeldKarpRoute(CanvasPoint[] points, int endIndex = -1)
        {
            var sw = Stopwatch.StartNew();
            int n = points.Length;
            int start = NearestIndexToCursor(points);

            var cities = new CanvasPoint[n];
            cities[0] = points[start];
            for (int i = 0, w = 1; i < n; i++)
                if (i != start)
                    cities[w++] = points[i];

            var distances = new int[n, n];
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                distances[i, j] = Chebyshev(cities[i], cities[j]);

            int subsetCount = 1 << n;
            const int INFINITY = int.MaxValue / 4;

            var dp = new int[subsetCount, n];
            var parents = new int[subsetCount, n];

            for (int i = 0; i < subsetCount; i++)
            for (int j = 0; j < n; j++)
            {
                dp[i, j] = INFINITY;
                parents[i, j] = -1;
            }

            dp[1, 0] = 0;
            // build up DP table
            for (int mask = 1; mask < subsetCount; mask++)
            {
                if ((mask & 1) == 0)
                    continue;

                for (int j = 1; j < n; j++)
                {
                    if ((mask & (1 << j)) == 0)
                        continue;

                    int previousMask = mask ^ (1 << j);
                    for (int k = 0; k < n; k++)
                    {
                        if ((previousMask & (1 << k)) == 0)
                            continue;

                        int cost = dp[previousMask, k] + distances[k, j];
                        if (cost < dp[mask, j])
                        {
                            dp[mask, j] = cost;
                            parents[mask, j] = k;
                        }
                    }
                }
            }

            // we don't return to the start, so just take the cheapest end city — unless
            // the caller pinned the end (bucket layers: end nearest the click).
            int fullMask = subsetCount - 1;
            int minCost = INFINITY;
            int lastCity = 0;
            if (endIndex >= 0)
            {
                // Map the points-index onto the cities array: cities[0] is the
                // start point, the rest follow the original order skipping it.
                lastCity = endIndex < start ? endIndex + 1 : endIndex;
            }
            else
            {
                for (int j = 1; j < n; j++)
                {
                    int cost = dp[fullMask, j];
                    if (cost < minCost)
                    {
                        minCost = cost;
                        lastCity = j;
                    }
                }
            }

            var tour = new List<CanvasPoint>(n);
            int currentMask = fullMask;
            int currentCity = lastCity;

            while (currentCity != 0)
            {
                tour.Add(cities[currentCity]);
                int prevCity = parents[currentMask, currentCity];
                currentMask ^= 1 << currentCity;
                currentCity = prevCity;
            }

            tour.Add(cities[0]);
            tour.Reverse();
            // omitted tour.Add(0) from example here.
#if DEBUG
            _log($"\tHeld-Karp TSP took {sw.ElapsedMilliseconds}ms");
#else
            if (sw.ElapsedMilliseconds > 5)
                _log($"\tHeld-Karp TSP took {sw.ElapsedMilliseconds}ms");
#endif

            return tour;
        }

        /// <summary>Greedy nearest-neighbour routing. Last-resort fallback for when OrTools returns no
        /// solution at all (very large layers). THIS IS NOT OPTIMAL!!, but should still be better than snaking</summary>
        /// <param name="endIndex">Optional index into <paramref name="inputPoints"/> the route
        /// must end at. The greedy run starts there and the result is reversed, so the
        /// route ends at that point. -1 keeps the existing behaviour (start nearest
        /// the cursor). Used for bucket-filled layers: end at the outline point
        /// nearest the bucket click.</param>
        private List<CanvasPoint> NearestNeighbourRoute(List<CanvasPoint> inputPoints, int endIndex = -1)
        {
#if DEBUG
            var sw = Stopwatch.StartNew();
#endif
            var points = inputPoints.ToArray();

            var ordered = new List<CanvasPoint>(points.Length);

            if (inputPoints.Count == 0)
            {
                return ordered;
            }
            else if (inputPoints.Count == 1)
            {
                ordered.Add(points[0]);
                return ordered;
            }

            // We are just going to go to the nearest point repeatedly.
            // With a pinned end, run the greedy from that end and reverse:
            // the route then ends at the pinned point (entry pays whatever
            // the greedy's far end costs — this is only the fallback path).
            var currentIndex = endIndex >= 0
                ? endIndex
                : NearestIndexToCursor(points);
            ordered.Add(points[currentIndex]);
            var visited = new bool[points.Length];
            visited[currentIndex] = true;

            for (int i = 0; i < points.Length - 1; i++)
            {
                var cur = points[currentIndex];
                int nearestIndex = -1;
                int nearestDist = int.MaxValue;

                for (int j = 0; j < points.Length; j++)
                {
                    if (visited[j])
                        continue;
                    int dist = Math.Max(
                        Math.Abs(points[j].X - cur.X),
                        Math.Abs(points[j].Y - cur.Y)
                    );
                    if (dist < nearestDist)
                    {
                        nearestDist = dist;
                        nearestIndex = j;
                    }
                }

                visited[nearestIndex] = true;
                ordered.Add(points[nearestIndex]);
                currentIndex = nearestIndex;
            }

            if (endIndex >= 0)
                ordered.Reverse();
#if DEBUG
            sw.Stop();
            _log($"\tNearest-neighbour TSP took {sw.ElapsedMilliseconds}ms");
#endif

            return ordered;
        }

        /// <summary>Routes a set of points into a draw order. Brute-forced for tiny layers, OrTools for the
        /// rest, with a nearest-neighbour fallback if OrTools returns no solution (huge layers). Always
        /// returns a usable route.</summary>
        /// <param name="endNear">Optional anchor the route must end next to: the route ends at
        /// the point in <paramref name="inputPoints"/> nearest this anchor (never the
        /// start point). Bucket-filled layers pass their bucket click here, so the
        /// outline ends adjacent to the click and the pre-click travel is a handful
        /// of moves instead of a cross-canvas run the game drops inputs on
        /// (Dec 13 2026: chain outline ended at (126,142), 140 moves from the
        /// click at (0,2), and the bucket never fired). Null keeps the old
        /// behaviour (cheapest end, start nearest the cursor).</param>
        private List<CanvasPoint> PerformTSP(
            List<CanvasPoint> inputPoints,
            float timeLimitSeconds,
            CanvasPoint? endNear = null
        )
        {
            var points = inputPoints.ToArray();

            if (points.Length <= 1)
                return inputPoints.ToList();

            // Small enough to solve exactly - faster and better than the heuristic, and dodges the
            // improvement limit being flaky on tiny instances.
            int closestPointIndex = NearestIndexToCursor(points);
            int endIndex = -1;
            if (endNear.HasValue)
            {
                // Never the start point: a path can't start and end on the same
                // point, and the end must be a distinct outline point.
                endIndex = IndexNearestTo(
                    points,
                    endNear.Value.X,
                    endNear.Value.Y,
                    exclude: closestPointIndex
                );
            }

            if (points.Length <= ExactMaxPoints)
                return HeldKarpRoute(points, endIndex);

            using var manager = endIndex >= 0
                ? new RoutingIndexManager(
                    points.Length,
                    1,
                    [closestPointIndex],
                    [endIndex]
                )
                : new RoutingIndexManager(points.Length, 1, closestPointIndex);
            using var routing = new RoutingModel(manager);

            int transitCallbackIndex = routing.RegisterTransitCallback(
                (fromIndex, toIndex) =>
                {
                    var fromNode = manager.IndexToNode(fromIndex);
                    var toNode = manager.IndexToNode(toIndex);
                    // A note: during testing I made a change trying to incentivize adjacent things
                    // since it can just hold A during... but the lowest value this can return is 1
                    // so there was no gain, it was already trying to do that lol.
                    return Math.Max(
                        Math.Abs(points[fromNode].X - points[toNode].X),
                        Math.Abs(points[fromNode].Y - points[toNode].Y)
                    );
                }
            );

            routing.SetArcCostEvaluatorOfAllVehicles(transitCallbackIndex);

            var searchParameters =
                operations_research_constraint_solver.DefaultRoutingSearchParameters();
            searchParameters.FirstSolutionStrategy = FirstSolutionStrategy
                .Types
                .Value
                .PathCheapestArc;
            searchParameters.LocalSearchMetaheuristic = LocalSearchMetaheuristic
                .Types
                .Value
                .GuidedLocalSearch;
            // need to get int seconds and int nanoseconds because... google.
            int seconds = (int)timeLimitSeconds;
            int nanoseconds = (int)((timeLimitSeconds - seconds) * 1_000_000_000);
            searchParameters.TimeLimit = new Google.Protobuf.WellKnownTypes.Duration
            {
                Seconds = seconds,
                Nanos = nanoseconds,
            };

            // These options, when both configured, enable early exits.
            // From testing the defaults SEEM to be decent, but theres a sore point around 16-40 points where
            // it often won't settle.
            if (_earlyExitEnabled)
                searchParameters.ImprovementLimitParameters =
                    new RoutingSearchParameters.Types.ImprovementSearchLimitParameters
                    {
                        ImprovementRateCoefficient = _earlyExitRateCoefficient,
                        ImprovementRateSolutionsDistance = _earlyExitSolutionsDistance,
                    };

            var sw = Stopwatch.StartNew();
            var solution = routing.SolveWithParameters(searchParameters);
            sw.Stop();

            if (solution is null)
            {
                _log(
                    $"\tTSP found no solution for {points.Length} pts in {sw.ElapsedMilliseconds}ms, "
                        + "falling back to nearest-neighbour."
                );
                return NearestNeighbourRoute(inputPoints, endIndex);
            }

            float timeLimitMs = timeLimitSeconds * 1000.0f;
            bool hitCeiling = sw.ElapsedMilliseconds >= timeLimitMs * 0.95f;
            if (!hitCeiling && _earlyExitEnabled)
                _log($"\tTSP converged early ({sw.ElapsedMilliseconds}ms vs {timeLimitMs:0}ms)");

            var optimizedRoute = new List<CanvasPoint>(points.Length);
            long index = routing.Start(0);
            while (routing.IsEnd(index) == false)
            {
                optimizedRoute.Add(points[manager.IndexToNode(index)]);
                index = solution.Value(routing.NextVar(index));
            }

            return optimizedRoute;
        }
    }
}
