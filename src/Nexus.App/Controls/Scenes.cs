using SkiaSharp;

namespace Nexus.App.Controls;

// The home screen's backgrounds. Each scene is a pure function of size and time (seconds), drawn
// as thin lines and small shapes in the text greys, so colour stays with the send button.
public static class Scenes
{
    public const string Surprise = "surprise", None = "none";

    private delegate void Scene(Brush p, double w, double h, double t, double[] me, Cursor at);
    private static readonly (string Id, string Name, Scene Draw)[] All =
    [
        ("contours", "Contours", Contours), ("orbits", "Orbits", Orbits), ("halftone", "Halftone", Halftone),
        ("branches", "Branches", Branches), ("drift", "Drift", Drift), ("ridges", "Ridges", Ridges),
    ];
    public static readonly string[] Ids = All.Select(s => s.Id).ToArray();
    public static string NameOf(string id) => All.FirstOrDefault(s => s.Id == id).Name ?? (id == None ? "None" : "Surprise me");
    public static string After(string id) => Ids[(Array.IndexOf(Ids, id) + 1) % Ids.Length];

    // The mouse, eased. Pull runs from 0 (away) to 1; Near says how strongly a point feels it.
    public readonly record struct Cursor(double X, double Y, double Pull)
    {
        public double Near(double x, double y, double reach) => Pull <= 0 ? 0 : Pull * Math.Exp(-((x - X) * (x - X) + (y - Y) * (y - Y)) / (reach * reach));
    }

    public readonly record struct Palette(SKColor Line, SKColor Ink, SKColor Ground);

    // me: the selected agent's outline, which every scene is built around.
    public static void Draw(SKCanvas canvas, string id, double w, double h, double t, double[] me, Cursor at, Palette colors, bool quiet)
    {
        if (All.FirstOrDefault(s => s.Id == id).Draw is not { } scene) return;
        using var brush = new Brush(canvas, colors);
        scene(brush, w, h, t, me, at);
        if (quiet) brush.Veil(w * .30, h * .40, w * .52, h * .62); // behind the headline and the list
    }

    private static readonly string[] Kinds =
        ["cookie9", "clover4", "gem", "flower", "pixel", "sunny", "pentagon", "puffy", "cookie4", "arch", "softburst", "oval", "diamond", "cookie6"];
    private static double[] Kind(int i) => Shapes.Get(Kinds[(i % Kinds.Length + Kinds.Length) % Kinds.Length]);
    private static readonly double[] Dot = Shapes.Get("circle");

    // A map: hills shaped like agents, with contour lines flowing down from their tops.
    private static void Contours(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        const double cell = 13;
        const int levels = 22;
        var u = Math.Min(w, h);
        int nx = (int)Math.Ceiling(w / cell) + 1, ny = (int)Math.Ceiling(h / cell) + 1;
        (double X, double Y, double R, double Top, double[] Shape)[] hills =
        [
            (.80, .40, .44, 1, me), (.36, 1.02, .36, .86, Shapes.Get("cookie6")), (1.04, 1, .36, .8, Shapes.Get("gem")),
            (.42, -.08, .34, .8, Shapes.Get("flower")), (-.02, .52, .28, .66, Shapes.Get("puffy")),
        ];
        var f = new double[nx * ny];
        for (var i = 0; i < hills.Length; i++)
        {
            ref var q = ref hills[i];
            q.X = q.X * w + 26 * Math.Sin(t / 9 + i * 2);
            q.Y = q.Y * h + 20 * Math.Cos(t / 11 + i * 3);
            var turn = 8 * Math.Sin(t / 14 + i) * Math.PI / 180;
            for (var y = 0; y < ny; y++)
                for (var x = 0; x < nx; x++)
                {
                    double dx = x * cell - q.X, dy = y * cell - q.Y, a = (Math.Atan2(dx, -dy) - turn) / Math.Tau;
                    a = (a - Math.Floor(a)) * Shapes.N;
                    var n = (int)a;
                    var r = Lerp(q.Shape[n % Shapes.N], q.Shape[(n + 1) % Shapes.N], a - n) * q.R * u;
                    f[y * nx + x] += q.Top / (1 + (dx * dx + dy * dy) / (r * r) * 1.5);
                }
        }
        if (at.Pull > 0) // a hill rises under the cursor
            for (var y = 0; y < ny; y++)
                for (var x = 0; x < nx; x++) f[y * nx + x] += .5 * at.Near(x * cell, y * cell, 120);
        var flow = t / 3.2;
        var passed = (int)Math.Floor(flow);
        for (var k = 0; k <= levels; k++)
        {
            var step = k + 1 - (flow - passed);
            var lv = .16 + step / levels;
            var o = new List<SKPoint>();
            for (var y = 0; y < ny - 1; y++)
                for (var x = 0; x < nx - 1; x++)
                {
                    double a = f[y * nx + x], b = f[y * nx + x + 1], c = f[(y + 1) * nx + x + 1], d = f[(y + 1) * nx + x];
                    var m = (a > lv ? 1 : 0) | (b > lv ? 2 : 0) | (c > lv ? 4 : 0) | (d > lv ? 8 : 0);
                    if (m is 0 or 15) continue;
                    double left = x * cell, top = y * cell;
                    SKPoint N() => P(left + cell * (lv - a) / (b - a), top);
                    SKPoint E() => P(left + cell, top + cell * (lv - b) / (c - b));
                    SKPoint S() => P(left + cell * (lv - d) / (c - d), top + cell);
                    SKPoint W() => P(left, top + cell * (lv - a) / (d - a));
                    switch (m)
                    {
                        case 1 or 14: o.Add(W()); o.Add(N()); break;
                        case 2 or 13: o.Add(N()); o.Add(E()); break;
                        case 4 or 11: o.Add(E()); o.Add(S()); break;
                        case 8 or 7: o.Add(S()); o.Add(W()); break;
                        case 3 or 12: o.Add(W()); o.Add(E()); break;
                        case 6 or 9: o.Add(N()); o.Add(S()); break;
                        case 5: o.Add(W()); o.Add(N()); o.Add(E()); o.Add(S()); break;
                        default: o.Add(N()); o.Add(E()); o.Add(S()); o.Add(W()); break;
                    }
                }
            p.Segments(o, (((k - passed) % 5 + 5) % 5 == 0 ? .85 : .36) * Math.Min(1, step / 3)); // every fifth line is strong
        }
        for (var i = 0; i < 3; i++) p.Fill(Outline(hills[i].Shape, hills[i].X, hills[i].Y, i == 0 ? 13 : 6, t * 6), i == 0 ? .9 : .5);
    }

    // The coordinator in the middle, workers circling it and reporting back.
    private static void Orbits(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        double cx = w * .80 + (at.X - w / 2) * .03 * at.Pull, cy = h * .42 + (at.Y - h / 2) * .03 * at.Pull;
        var (sin, cos) = Math.SinCos(-.38);
        SKPoint At(double r, double a) { double x = r * Math.Cos(a), y = r * .46 * Math.Sin(a); return P(cx + x * cos - y * sin, cy + x * sin + y * cos); }
        SKPoint[] Arc(double r, double a, double b, int n) => Enumerable.Range(0, n + 1).Select(i => At(r, a + (b - a) * i / n)).ToArray();
        static double Radius(int i) => 118 + i * 62 + i * i * 3.4;
        for (var i = 0; i < 12; i++)
        {
            p.Line(Arc(Radius(i), 0, Math.Tau, 160), .62 - i * .035, true);
            if (i % 3 != 1) continue;
            var ticks = new List<SKPoint>();
            for (int j = 0, n = 72 + i * 12; j < n; j++)
            {
                var a = Math.Tau * j / n + t * .01;
                ticks.Add(At(Radius(i), a));
                ticks.Add(At(Radius(i) + (j % 6 == 0 ? 13 : 6), a));
            }
            p.Segments(ticks, .5);
        }
        for (var j = 5; j >= 0; j--)
        {
            var o = Outline(me, cx, cy, 34 + j * 11, t * (j % 2 == 0 ? 5 : -5) + j * 7);
            if (j == 5) p.Clear(o);
            p.Line(o, .85 - j * .1, true);
        }
        p.Fill(Outline(me, cx, cy, 22, t * 9), .95);
        for (var i = 0; i < 12; i++)
            for (var b = 0; b < 1 + i % 3; b++)
            {
                var s = i * 7 + b;
                var dir = i % 4 == 3 ? -1 : 1;
                var a = Hash(s) * Math.Tau + t * (.30 / (1 + i * .32)) * dir;
                var o0 = At(Radius(i), a);
                var near = at.Near(o0.X, o0.Y, 230);
                if (near > .05) p.Segments([o0, P(at.X, at.Y)], near); // workers in reach link to the cursor
                for (var q = 0; q < 6; q++) p.Line(Arc(Radius(i), a - dir * (q + 1) * .09, a - dir * q * .09, 6), .9 - q * .15, false, 1.6f);
                var size = (7 + Hash(s + 3) * 13) * (1 + near * .7);
                var o = Outline(Kind(s), o0.X, o0.Y, size, t * 20 * dir + s * 30, 2);
                if (s % 3 != 0) p.Fill(o, .92);
                else { p.Clear(o); p.Line(o, 1, true, 1.4f); p.Fill(Outline(Kind(s), o0.X, o0.Y, size * .4, 0, 4), .9); }
                var m = (t / 5 + Hash(s + 8)) % 1;
                if (s % 2 == 0 || m >= .5) continue;
                p.Segments([o0, P(cx, cy)], .22);
                p.Fill(Outline(Dot, Lerp(o0.X, cx, Ease(m * 2)), Lerp(o0.Y, cy, Ease(m * 2)), 3, 0, 12), .9);
            }
    }

    // A field of dots that swell into the agent's shape as waves pass.
    private static void Halftone(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        const double gap = 30;
        List<SKPoint[]>[] by = [[], [], [], []];
        for (var j = 0; j * gap * .92 < h + gap; j++)
            for (var i = 0; i * gap < w + gap; i++)
            {
                double x = i * gap + j % 2 * gap / 2, y = j * gap * .92;
                var v = .5 + .5 * Math.Sin(Far(x - w * (.82 + .05 * Math.Sin(t / 8)), y - h * .4) * .017 - t * .75);
                var u = .5 + .5 * Math.Sin(Far(x - w * .25, y - h * (1.1 + .05 * Math.Cos(t / 7))) * .021 - t * .55);
                var near = at.Near(x, y, 130);
                var k = Lerp(v * .62 + u * .38, 1, near * .85);
                var r = 1.2 + Math.Pow(k, 2.2) * 12.5;
                by[Math.Min(3, (int)(k * 4))].Add(r < 3.4 ? Outline(Dot, x, y, r, 0, 15) : Outline(Mix(Dot, me, Ease((r - 3.4) / 3)), x, y, r, t * 8 + (i + j) * 6 + near * 90, 3));
            }
        for (var i = 0; i < 4; i++) p.Fill(by[i], i == 3 ? .42 : i == 2 ? .34 : .30);
    }

    // Worktrees: branches leave the main lines, collect commits and merge back.
    private static void Branches(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        var x = t * 16;
        // Lines part around the cursor.
        SKPoint Bend(double px, double py)
        {
            var near = at.Near(px, py, 110);
            return near < .01 ? P(px, py) : P(px, py + near * 46 * Math.Tanh((py - at.Y) / 24));
        }
        double[] mains = [.13, .47, .84];
        List<SKPoint[]>[] commits = [[], [], [], [], []]; // by strength, each drawn in one go
        var merges = new List<SKPoint[]>();
        for (var m = 0; m < mains.Length; m++)
        {
            var y = h * mains[m];
            p.Line(Enumerable.Range(0, 81).Select(i => Bend(w * i / 80, y)).ToArray(), .95, false, 1.6f);
            for (var l = -4; l <= 4; l++)
            {
                if (l == 0) continue;
                var a = Math.Abs(l);
                double y1 = y + l * h * .037, every = 300 + a * 150 + 90 * Hash(m * 9 + l + 5), shift = Hash(m * 31 + l + 70) * every, c = 40 + a * 24;
                for (var k = (int)Math.Floor((x - shift) / every) - 1; k * every + shift < x + w + every; k++)
                {
                    var s = m * 100 + l * 10 + k * 3.7;
                    double x0 = k * every + shift - x, x1 = x0 + every * (.62 + .26 * Hash(s));
                    if (x1 < -30 || x0 > w + 30 || x1 - x0 < 2 * c + 30) continue;
                    var kind = Kind(k * 5 + l + m * 3);
                    double Height(double at) => at < x0 + c ? Lerp(y, y1, Ease((at - x0) / c)) : at > x1 - c ? Lerp(y1, y, Ease((at - x1 + c) / c)) : y1;
                    void Commit(double[] shape, double px, double r, double deg, int step, int row) { var q = Bend(px, Height(px)); commits[row].Add(Outline(shape, q.X, q.Y, r * (1 + at.Near(px, q.Y, 110) * .8), deg, step)); }
                    var pieces = Math.Max(24, (int)((x1 - x0) / 10));
                    var line = Enumerable.Range(0, pieces + 1).Select(i => x0 + (x1 - x0) * i / pieces).Select(px => Bend(px, Height(px))).ToArray();
                    p.Line(line, .78 - a * .1, false);
                    for (var q = x0 + c; q <= x1 - c + 1; q += 44) Commit(kind, q, 4.6, 0, 6, a);
                    Commit(Dot, Lerp(x0, x1, (t / 4 + Hash(s + 2)) % 1), 3.4, 0, 10, 0);
                    var end = Bend(x1, y);
                    merges.Add(Outline(k % 3 == 0 ? me : kind, end.X, end.Y, 10, t * 12, 2));
                }
            }
        }
        for (var i = 0; i < commits.Length; i++) p.Fill(commits[i], i == 0 ? 1 : .78 - i * .1);
        foreach (var m in merges) { p.Clear(m); p.Line(m, 1, true, 1.3f); }
    }

    // Shapes of every kind floating past at different depths, slowly turning into each other.
    private static void Drift(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        const int count = 54;
        for (var i = 0; i < count; i++)
        {
            double z = (i + 1.0) / count, r = 8 + z * 26 + z * z * z * 118, v = 4 + z * 13;
            double x = Wrap(Hash(i) * (w + 2 * r) + t * v * .8, w + 2 * r) - r, y = Wrap(Hash(i + 50) * (h + 2 * r) - t * v * .45, h + 2 * r) - r;
            // Shapes move out of the cursor's way, the near ones furthest.
            double ax = x - at.X, ay = y - at.Y, far = Math.Max(1, Far(ax, ay)), push = at.Near(x, y, 150 + r) * (30 + 90 * z);
            (x, y) = (x + ax / far * push, y + ay / far * push);
            var c = t / 7 + Hash(i + 9) * 9;
            var a = (int)Math.Floor(c);
            var shape = Mix(i % 9 == 0 ? me : Kind(a + i), i % 9 == 0 ? me : Kind(a + i + 1), Ease((c - a) * 5 - 4));
            var turn = (i % 2 == 1 ? 1 : -1) * t * (9 - 6 * z) + i * 40;
            var step = r < 30 ? 3 : r < 60 ? 2 : 1;
            var o = Outline(shape, x, y, r, turn, step);
            if (i % 4 == 1) p.Fan(o, .12 + .6 * (1 - z) * (1 - z)); else p.Clear(o);
            p.Line(o, .55 + .4 * z, true);
            if (i % 4 == 2) for (var j = 1; j < 5; j++) p.Line(Outline(shape, x, y, r * (1 - j * .17), turn + j * 5, step), .5 - j * .07, true);
            if (i % 4 == 3) p.Hatch(o, Math.Max(5, r / 11), .6);
        }
    }

    // Rolling hills, line behind line. Drawn front to back against a rising horizon, so only the
    // parts in sight are drawn and nothing has to be filled to hide the rest.
    private static void Ridges(Brush p, double w, double h, double t, double[] me, Cursor at)
    {
        const int rows = 38;
        const double step = 9;
        var n = (int)(w / step) + 4;
        var horizon = Enumerable.Repeat(double.MaxValue, n).ToArray();
        var swell = new (double Right, double Left)[n];
        for (var i = 0; i < n; i++)
        {
            var along = (i - 1) * step / w;
            swell[i] = (Math.Exp(-Math.Pow((along - .80 + .05 * Math.Sin(t / 10)) / .26, 2)) + .07, .55 * Math.Exp(-Math.Pow((along - .16) / .17, 2)));
        }
        for (var r = rows - 1; r >= 0; r--)
        {
            double k = r / (rows - 1.0), y = h * (.05 + 1.03 * k), y0 = 0, gap0 = 0;
            var seen = new List<SKPoint>();
            for (var i = 0; i < n; i++)
            {
                var x = (i - 1) * step;
                var s = Math.Sin(x * .013 + r * .55 + t * .32) + .7 * Math.Sin(x * .029 - r * .9 - t * .41)
                        + .45 * Math.Sin(x * .057 + r * 1.7 + t * .53) + .25 * Math.Sin(x * .11 - r * 2.3 - t * .7);
                var y1 = y - (swell[i].Right + swell[i].Left * k) * (30 + 58 * k) * Math.Pow(Math.Max(0, .5 + s * .3), 1.5) - at.Near(x, y, 105) * (34 + s * 9);
                var gap = Math.Min(horizon[i], 1e6) - y1; // above the horizon: in sight
                if (i > 0 && (gap > 0 || gap0 > 0))
                {
                    var cut = gap0 / (gap0 - gap); // where it crosses the horizon, if it does
                    seen.Add(gap0 > 0 ? P(x - step, y0) : P(x - step * (1 - cut), Lerp(y0, y1, cut)));
                    seen.Add(gap > 0 ? P(x, y1) : P(x - step * (1 - cut), Lerp(y0, y1, cut)));
                }
                horizon[i] = Math.Min(horizon[i], y1);
                (y0, gap0) = (y1, gap);
            }
            p.Segments(seen, .42 + .5 * k);
        }
    }

    private static SKPoint P(double x, double y) => new((float)x, (float)y);
    private static double Lerp(double a, double b, double k) => a + (b - a) * k;
    private static double Far(double x, double y) => Math.Sqrt(x * x + y * y);
    private static double Wrap(double x, double size) => (x % size + size) % size;
    private static double Ease(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }
    private static double Hash(double n) { var v = Math.Sin(n * 127.1 + 11.7) * 43758.5453; return v - Math.Floor(v); }

    private static double[] Mix(double[] a, double[] b, double k)
    {
        if (k <= 0 || a == b) return a;
        var o = new double[a.Length];
        for (var i = 0; i < o.Length; i++) o[i] = Lerp(a[i], b[i], k);
        return o;
    }

    private static readonly (float Sin, float Cos)[] Turn =
        Enumerable.Range(0, Shapes.N).Select(i => Math.SinCos(Math.Tau * i / Shapes.N)).Select(a => ((float)a.Sin, (float)a.Cos)).ToArray();

    private static SKPoint[] Outline(double[] shape, double x, double y, double r, double degrees, int step = 1)
    {
        var o = new SKPoint[Shapes.N / step];
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        float s = (float)(sin * r), c = (float)(cos * r), left = (float)x, top = (float)y;
        for (var i = 0; i < o.Length; i++)
        {
            var (ts, tc) = Turn[i * step];
            var q = (float)shape[i * step];
            o[i] = new SKPoint(left + q * (ts * c + tc * s), top - q * (tc * c - ts * s));
        }
        return o;
    }

    // Straight to Skia: through Avalonia's own geometry the same lines cost three times the CPU.
    private sealed class Brush(SKCanvas canvas, Palette c) : IDisposable
    {
        private readonly SKPaint _paint = new() { IsAntialias = true };
        public void Dispose() => _paint.Dispose();

        private void Use(SKColor color, double alpha, bool stroke, float width = 0)
        {
            _paint.Color = color.WithAlpha((byte)(color.Alpha * Math.Clamp(alpha, 0, 1)));
            _paint.IsStroke = stroke;
            _paint.StrokeWidth = width == 1 ? 0 : width; // 0 = one device pixel, Skia's fastest line
        }

        public void Line(SKPoint[] o, double alpha, bool closed, float width = 1)
        {
            using var path = new SKPath();
            path.AddPoly(o, closed);
            Use(c.Line, alpha, true, width);
            canvas.DrawPath(path, _paint);
        }

        public void Segments(IReadOnlyCollection<SKPoint> o, double alpha)
        {
            if (o.Count == 0) return;
            Use(c.Line, alpha, true);
            canvas.DrawPoints(SKPointMode.Lines, [.. o], _paint);
        }

        public void Fill(SKPoint[] o, double alpha) => Fill([o], alpha);
        public void Fill(List<SKPoint[]> all, double alpha) => Paint(all, c.Ink, alpha);
        public void Clear(SKPoint[] o) => Fan(o, c.Ground, 1); // hides what lies behind

        // Every outline can be seen whole from its middle, so it fills as a fan of triangles, far
        // cheaper than a path. Its edge is not smoothed: always draw a line over it.
        public void Fan(SKPoint[] o, double alpha) => Fan(o, c.Ink, alpha);
        private void Fan(SKPoint[] o, SKColor color, double alpha)
        {
            var middle = P(o.Average(q => q.X), o.Average(q => q.Y));
            using var fan = SKVertices.CreateCopy(SKVertexMode.TriangleFan, [middle, .. o, o[0]], null);
            Use(color, alpha, false);
            canvas.DrawVertices(fan, SKBlendMode.Dst, _paint);
        }

        private void Paint(List<SKPoint[]> all, SKColor color, double alpha)
        {
            using var path = new SKPath();
            foreach (var o in all) path.AddPoly(o, true);
            Use(color, alpha, false);
            canvas.DrawPath(path, _paint);
        }

        // Slanted lines across a shape, cut where they meet its outline.
        public void Hatch(SKPoint[] outline, double gap, double alpha)
        {
            const float slope = -.7f;
            var o = new List<SKPoint>();
            var hits = new List<SKPoint>();
            var first = outline.Min(q => q.Y - slope * q.X);
            var last = outline.Max(q => q.Y - slope * q.X);
            for (var d = first + gap / 2; d < last; d += gap)
            {
                hits.Clear();
                for (var i = 0; i < outline.Length; i++)
                {
                    SKPoint a = outline[i], b = outline[(i + 1) % outline.Length];
                    double da = a.Y - slope * a.X - d, db = b.Y - slope * b.X - d;
                    if (da < 0 != db < 0) hits.Add(P(Lerp(a.X, b.X, da / (da - db)), Lerp(a.Y, b.Y, da / (da - db))));
                }
                hits.Sort((a, b) => a.X.CompareTo(b.X));
                o.AddRange(hits);
            }
            Segments(o, alpha);
        }

        public void Veil(double x, double y, double rx, double ry)
        {
            canvas.Save();
            canvas.Translate((float)x, (float)y);
            canvas.Scale((float)rx, (float)ry);
            using var shade = SKShader.CreateRadialGradient(default, 1, [c.Ground.WithAlpha(224), c.Ground.WithAlpha(196), c.Ground.WithAlpha(0)], [0, .55f, 1], SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shade };
            canvas.DrawRect(-1, -1, 2, 2, paint);
            canvas.Restore();
        }
    }
}
