using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using StbImageSharp;
using StbImageWriteSharp;
using System.Linq;

namespace AkerMcp.Server
{
    /// <summary>An 8-bit RGBA colour, not premultiplied, in sRGB as written.</summary>
    public readonly struct Rgba : IEquatable<Rgba>
    {
        public readonly byte R, G, B, A;

        public Rgba(byte r, byte g, byte b, byte a)
        {
            R = r; G = g; B = b; A = a;
        }

        public static readonly Rgba Transparent = new Rgba(0, 0, 0, 0);
        public static readonly Rgba Black = new Rgba(0, 0, 0, 255);

        public Rgba WithOpacity(double opacity)
            => opacity >= 1.0 ? this : new Rgba(R, G, B, (byte)Math.Clamp(Math.Round(A * Math.Max(0, opacity)), 0, 255));

        public bool Equals(Rgba other) => R == other.R && G == other.G && B == other.B && A == other.A;
        public override bool Equals(object? obj) => obj is Rgba other && Equals(other);
        public override int GetHashCode() => (R << 24) | (G << 16) | (B << 8) | A;
        public override string ToString() => $"Rgba({R}, {G}, {B}, {A})";

        /// <summary>
        /// Hex without its '#' (rgb, rgba, rrggbb, rrggbbaa) or a CSS colour name, case-insensitive. The forms ImageSharp's
        /// Color.TryParse took, which the sprite specs written so far use.
        /// </summary>
        public static bool TryParse(string text, out Rgba color)
        {
            color = default;
            var s = text.Trim();
            if (CssNames.TryGetValue(s, out var named)) { color = named; return true; }
            if (s.StartsWith('#')) s = s.Substring(1);
            if (s.Length is not (3 or 4 or 6 or 8)) return false;
            foreach (var c in s)
                if (!Uri.IsHexDigit(c)) return false;
            if (s.Length <= 4)
                s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]) + (s.Length == 4 ? string.Concat(s[3], s[3]) : "");
            byte Byte(int at) => byte.Parse(s.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            color = new Rgba(Byte(0), Byte(2), Byte(4), s.Length == 8 ? Byte(6) : (byte)255);
            return true;
        }

        private static readonly Dictionary<string, Rgba> CssNames = BuildNames();

        private static Dictionary<string, Rgba> BuildNames()
        {
            // The CSS Color Module's named colours (and rebeccapurple), as ImageSharp knew them.
            const string table =
                "aliceblue F0F8FF antiquewhite FAEBD7 aqua 00FFFF aquamarine 7FFFD4 azure F0FFFF beige F5F5DC bisque FFE4C4 " +
                "black 000000 blanchedalmond FFEBCD blue 0000FF blueviolet 8A2BE2 brown A52A2A burlywood DEB887 cadetblue 5F9EA0 " +
                "chartreuse 7FFF00 chocolate D2691E coral FF7F50 cornflowerblue 6495ED cornsilk FFF8DC crimson DC143C cyan 00FFFF " +
                "darkblue 00008B darkcyan 008B8B darkgoldenrod B8860B darkgray A9A9A9 darkgreen 006400 darkgrey A9A9A9 " +
                "darkkhaki BDB76B darkmagenta 8B008B darkolivegreen 556B2F darkorange FF8C00 darkorchid 9932CC darkred 8B0000 " +
                "darksalmon E9967A darkseagreen 8FBC8F darkslateblue 483D8B darkslategray 2F4F4F darkslategrey 2F4F4F " +
                "darkturquoise 00CED1 darkviolet 9400D3 deeppink FF1493 deepskyblue 00BFFF dimgray 696969 dimgrey 696969 " +
                "dodgerblue 1E90FF firebrick B22222 floralwhite FFFAF0 forestgreen 228B22 fuchsia FF00FF gainsboro DCDCDC " +
                "ghostwhite F8F8FF gold FFD700 goldenrod DAA520 gray 808080 green 008000 greenyellow ADFF2F grey 808080 " +
                "honeydew F0FFF0 hotpink FF69B4 indianred CD5C5C indigo 4B0082 ivory FFFFF0 khaki F0E68C lavender E6E6FA " +
                "lavenderblush FFF0F5 lawngreen 7CFC00 lemonchiffon FFFACD lightblue ADD8E6 lightcoral F08080 lightcyan E0FFFF " +
                "lightgoldenrodyellow FAFAD2 lightgray D3D3D3 lightgreen 90EE90 lightgrey D3D3D3 lightpink FFB6C1 " +
                "lightsalmon FFA07A lightseagreen 20B2AA lightskyblue 87CEFA lightslategray 778899 lightslategrey 778899 " +
                "lightsteelblue B0C4DE lightyellow FFFFE0 lime 00FF00 limegreen 32CD32 linen FAF0E6 magenta FF00FF maroon 800000 " +
                "mediumaquamarine 66CDAA mediumblue 0000CD mediumorchid BA55D3 mediumpurple 9370DB mediumseagreen 3CB371 " +
                "mediumslateblue 7B68EE mediumspringgreen 00FA9A mediumturquoise 48D1CC mediumvioletred C71585 " +
                "midnightblue 191970 mintcream F5FFFA mistyrose FFE4E1 moccasin FFE4B5 navajowhite FFDEAD navy 000080 " +
                "oldlace FDF5E6 olive 808000 olivedrab 6B8E23 orange FFA500 orangered FF4500 orchid DA70D6 " +
                "palegoldenrod EEE8AA palegreen 98FB98 paleturquoise AFEEEE palevioletred DB7093 papayawhip FFEFD5 " +
                "peachpuff FFDAB9 peru CD853F pink FFC0CB plum DDA0DD powderblue B0E0E6 purple 800080 rebeccapurple 663399 " +
                "red FF0000 rosybrown BC8F8F royalblue 4169E1 saddlebrown 8B4513 salmon FA8072 sandybrown F4A460 " +
                "seagreen 2E8B57 seashell FFF5EE sienna A0522D silver C0C0C0 skyblue 87CEEB slateblue 6A5ACD slategray 708090 " +
                "slategrey 708090 snow FFFAFA springgreen 00FF7F steelblue 4682B4 tan D2B48C teal 008080 thistle D8BFD8 " +
                "tomato FF6347 turquoise 40E0D0 violet EE82EE wheat F5DEB3 white FFFFFF whitesmoke F5F5F5 yellow FFFF00 " +
                "yellowgreen 9ACD32";
            var parts = table.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var names = new Dictionary<string, Rgba>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i + 1 < parts.Length; i += 2)
            {
                var hex = parts[i + 1];
                names[parts[i]] = new Rgba(Convert.ToByte(hex.Substring(0, 2), 16), Convert.ToByte(hex.Substring(2, 2), 16),
                    Convert.ToByte(hex.Substring(4, 2), 16), 255);
            }
            return names;
        }
    }

    /// <summary>
    /// A path of figures, each lines and Bézier curves from a start point, open or closed, in the coordinates it was built
    /// in. It is flattened to polylines only when drawn, after the transform to pixels, so curves are smooth at any scale.
    /// </summary>
    public sealed class PathShape
    {
        public enum SegmentKind { Line, Quadratic, Cubic }

        public readonly struct Segment
        {
            public readonly SegmentKind Kind;
            public readonly Vector2 C1, C2, End;

            public Segment(SegmentKind kind, Vector2 c1, Vector2 c2, Vector2 end)
            {
                Kind = kind; C1 = c1; C2 = c2; End = end;
            }
        }

        public sealed class Figure
        {
            public Vector2 Start { get; }
            public List<Segment> Segments { get; } = new List<Segment>();
            public bool IsClosed { get; internal set; }
            public Figure(Vector2 start) => Start = start;
        }

        public List<Figure> Figures { get; } = new List<Figure>();

        /// <summary>
        /// The figures as polylines in the target space, curves split until each piece strays less than
        /// <paramref name="tolerance"/> from its curve (a uniform split; the bound on its error is the curve's largest second
        /// difference). A figure with no segment is left out.
        /// </summary>
        public List<Polyline> Flatten(Matrix3x2 transform, float tolerance = 0.2f)
        {
            var result = new List<Polyline>();
            foreach (var figure in Figures)
            {
                if (figure.Segments.Count == 0) continue;
                var points = new List<Vector2>();
                var cur = Vector2.Transform(figure.Start, transform);
                points.Add(cur);
                foreach (var seg in figure.Segments)
                {
                    var end = Vector2.Transform(seg.End, transform);
                    if (seg.Kind == SegmentKind.Line)
                    {
                        points.Add(end);
                    }
                    else if (seg.Kind == SegmentKind.Quadratic)
                    {
                        var c = Vector2.Transform(seg.C1, transform);
                        float dd = (cur - 2 * c + end).Length();
                        int n = Pieces(0.25f * dd, tolerance);
                        for (int i = 1; i <= n; i++)
                        {
                            float t = (float)i / n, u = 1 - t;
                            points.Add(u * u * cur + 2 * u * t * c + t * t * end);
                        }
                    }
                    else
                    {
                        var c1 = Vector2.Transform(seg.C1, transform);
                        var c2 = Vector2.Transform(seg.C2, transform);
                        float dd = Math.Max((cur - 2 * c1 + c2).Length(), (c1 - 2 * c2 + end).Length());
                        int n = Pieces(0.75f * dd, tolerance);
                        for (int i = 1; i <= n; i++)
                        {
                            float t = (float)i / n, u = 1 - t;
                            points.Add(u * u * u * cur + 3 * u * u * t * c1 + 3 * u * t * t * c2 + t * t * t * end);
                        }
                    }
                    cur = end;
                }
                result.Add(new Polyline(points.ToArray(), figure.IsClosed));
            }
            return result;
        }

        private static int Pieces(float bound, float tolerance)
            => (int)Math.Clamp(Math.Ceiling(Math.Sqrt(bound / Math.Max(tolerance, 1e-3f))), 1, 1000);
    }

    /// <summary>
    /// Builds a <see cref="PathShape"/> as ImageSharp's PathBuilder did: StartFigure, AddLine(from, to) and the curves from
    /// the current point, CloseFigure. A segment that does not start where the last one ended is joined to it by a line.
    /// </summary>
    public sealed class PathBuilder
    {
        private readonly PathShape _shape = new PathShape();
        private PathShape.Figure? _figure;
        private Vector2 _end;

        public void StartFigure() => _figure = null;

        public void CloseFigure()
        {
            if (_figure != null) _figure.IsClosed = true;
            _figure = null;
        }

        private void From(Vector2 start)
        {
            if (_figure == null)
            {
                _figure = new PathShape.Figure(start);
                _shape.Figures.Add(_figure);
                _end = start;
            }
            else if (_end != start)
            {
                _figure.Segments.Add(new PathShape.Segment(PathShape.SegmentKind.Line, default, default, start));
                _end = start;
            }
        }

        public void AddLine(Vector2 from, Vector2 to)
        {
            From(from);
            _figure!.Segments.Add(new PathShape.Segment(PathShape.SegmentKind.Line, default, default, to));
            _end = to;
        }

        public void AddLines(IReadOnlyList<Vector2> points)
        {
            for (int i = 1; i < points.Count; i++) AddLine(points[i - 1], points[i]);
        }

        public void AddQuadraticBezier(Vector2 from, Vector2 control, Vector2 to)
        {
            From(from);
            _figure!.Segments.Add(new PathShape.Segment(PathShape.SegmentKind.Quadratic, control, default, to));
            _end = to;
        }

        public void AddCubicBezier(Vector2 from, Vector2 c1, Vector2 c2, Vector2 to)
        {
            From(from);
            _figure!.Segments.Add(new PathShape.Segment(PathShape.SegmentKind.Cubic, c1, c2, to));
            _end = to;
        }

        public PathShape Build() => _shape;

        /// <summary>A closed polygon through the points.</summary>
        public static PathShape Polygon(IReadOnlyList<Vector2> points)
        {
            var pb = new PathBuilder();
            pb.AddLines(points);
            pb.CloseFigure();
            return pb.Build();
        }

        /// <summary>An ellipse as four cubic curves (the circle's error is under 0.03% of its radius).</summary>
        public static PathShape Ellipse(float cx, float cy, float rx, float ry)
        {
            const float k = 0.5522847498f;
            float kx = rx * k, ky = ry * k;
            var pb = new PathBuilder();
            var right = new Vector2(cx + rx, cy);
            var bottom = new Vector2(cx, cy + ry);
            var left = new Vector2(cx - rx, cy);
            var top = new Vector2(cx, cy - ry);
            pb.AddCubicBezier(right, new Vector2(cx + rx, cy + ky), new Vector2(cx + kx, cy + ry), bottom);
            pb.AddCubicBezier(bottom, new Vector2(cx - kx, cy + ry), new Vector2(cx - rx, cy + ky), left);
            pb.AddCubicBezier(left, new Vector2(cx - rx, cy - ky), new Vector2(cx - kx, cy - ry), top);
            pb.AddCubicBezier(top, new Vector2(cx + kx, cy - ry), new Vector2(cx + rx, cy - ky), right);
            pb.CloseFigure();
            return pb.Build();
        }

        /// <summary>A rectangle with corners rounded to radius r (each corner a quarter circle as one cubic).</summary>
        public static PathShape RoundedRect(float x, float y, float w, float h, float r)
        {
            const float k = 0.5522847498f;
            float kr = r * k;
            var pb = new PathBuilder();
            pb.AddLine(new Vector2(x + r, y), new Vector2(x + w - r, y));
            pb.AddCubicBezier(new Vector2(x + w - r, y), new Vector2(x + w - r + kr, y), new Vector2(x + w, y + r - kr), new Vector2(x + w, y + r));
            pb.AddLine(new Vector2(x + w, y + r), new Vector2(x + w, y + h - r));
            pb.AddCubicBezier(new Vector2(x + w, y + h - r), new Vector2(x + w, y + h - r + kr), new Vector2(x + w - r + kr, y + h), new Vector2(x + w - r, y + h));
            pb.AddLine(new Vector2(x + w - r, y + h), new Vector2(x + r, y + h));
            pb.AddCubicBezier(new Vector2(x + r, y + h), new Vector2(x + r - kr, y + h), new Vector2(x, y + h - r + kr), new Vector2(x, y + h - r));
            pb.AddLine(new Vector2(x, y + h - r), new Vector2(x, y + r));
            pb.AddCubicBezier(new Vector2(x, y + r), new Vector2(x, y + r - kr), new Vector2(x + r - kr, y), new Vector2(x + r, y));
            pb.CloseFigure();
            return pb.Build();
        }
    }

    /// <summary>A flattened figure: its points, and whether its last point joins its first.</summary>
    public readonly struct Polyline
    {
        public readonly Vector2[] Points;
        public readonly bool Closed;

        public Polyline(Vector2[] points, bool closed)
        {
            Points = points;
            Closed = closed;
        }
    }

    /// <summary>What a shape is painted with: a colour, or a linear gradient between two points.</summary>
    public abstract class Paint
    {
        /// <summary>The paint at (x, y), premultiplied, each channel 0..1.</summary>
        public abstract Vector4 At(float x, float y);

        protected static Vector4 Premultiplied(Rgba c)
        {
            float a = c.A / 255f;
            return new Vector4(c.R / 255f * a, c.G / 255f * a, c.B / 255f * a, a);
        }
    }

    public sealed class SolidPaint : Paint
    {
        private readonly Vector4 _color;
        public SolidPaint(Rgba color) => _color = Premultiplied(color);
        public override Vector4 At(float x, float y) => _color;
    }

    /// <summary>
    /// A linear gradient: the colour at a point is the stops' at its projection on the line from p1 to p2, the first stop's
    /// before the line and the last's after it. Stops are interpolated as written (sRGB, not premultiplied).
    /// </summary>
    public sealed class LinearGradientPaint : Paint
    {
        private readonly Vector2 _p1, _d;
        private readonly (float offset, Vector4 color)[] _stops;

        public LinearGradientPaint(Vector2 p1, Vector2 p2, IReadOnlyList<(float offset, Rgba color)> stops)
        {
            _p1 = p1;
            _d = p2 - p1;
            var sorted = new List<(float, Vector4)>();
            foreach (var (offset, color) in stops)
                sorted.Add((Math.Clamp(offset, 0f, 1f), new Vector4(color.R, color.G, color.B, color.A) / 255f));
            // Stable: stops at the same offset keep the order written.
            _stops = sorted.Select((s, i) => (s, i)).OrderBy(p => p.s.Item1).ThenBy(p => p.i).Select(p => p.s).ToArray();
        }

        public override Vector4 At(float x, float y)
        {
            // In double: a gradient line of 1e37 is a finite spec, and its squared length in float is infinite (t NaN).
            double dx = x - _p1.X, dy = y - _p1.Y;
            double lengthSquared = (double)_d.X * _d.X + (double)_d.Y * _d.Y;
            double projected = lengthSquared > 0 ? (dx * _d.X + dy * _d.Y) / lengthSquared : 0;
            float t = double.IsFinite(projected) ? (float)projected : 0f;
            Vector4 c;
            if (t <= _stops[0].offset) c = _stops[0].color;
            else if (t >= _stops[^1].offset) c = _stops[^1].color;
            else
            {
                int i = 1;
                while (i < _stops.Length - 1 && _stops[i].offset < t) i++;
                var (o0, c0) = _stops[i - 1];
                var (o1, c1) = _stops[i];
                float f = o1 > o0 ? (t - o0) / (o1 - o0) : 1f;
                c = Vector4.Lerp(c0, c1, f);
            }
            return new Vector4(c.X * c.W, c.Y * c.W, c.Z * c.W, c.W);
        }
    }

    /// <summary>
    /// An RGBA canvas, premultiplied floats, that fills polygons with anti-aliased edges: each pixel row is sampled on four
    /// sub-rows, and along each the covered length of the pixel is exact. Painted source-over.
    /// </summary>
    public sealed class Canvas
    {
        private const int SubRows = 4;

        public int Width { get; }
        public int Height { get; }
        private readonly float[] _px;

        public Canvas(int width, int height)
        {
            Width = width;
            Height = height;
            _px = new float[(long)width * height * 4 > int.MaxValue ? throw new ArgumentException("canvas too large") : width * height * 4];
        }

        public void Clear(Rgba color)
        {
            float a = color.A / 255f;
            float r = color.R / 255f * a, g = color.G / 255f * a, b = color.B / 255f * a;
            for (int i = 0; i < _px.Length; i += 4)
            {
                _px[i] = r; _px[i + 1] = g; _px[i + 2] = b; _px[i + 3] = a;
            }
        }

        private readonly struct Edge
        {
            public readonly float YTop, YBottom, XAtTop, Slope;
            public readonly int Direction;

            public Edge(Vector2 a, Vector2 b)
            {
                Direction = b.Y > a.Y ? 1 : -1;
                var top = b.Y > a.Y ? a : b;
                var bottom = b.Y > a.Y ? b : a;
                YTop = top.Y;
                YBottom = bottom.Y;
                XAtTop = top.X;
                Slope = (bottom.X - top.X) / (bottom.Y - top.Y);
            }
        }

        /// <summary>
        /// Fills the polygons (every polyline taken as closed) with <paramref name="paint"/>: inside is a non-zero winding
        /// number, or an odd number of crossings with <paramref name="nonZero"/> false.
        /// </summary>
        public void Fill(IReadOnlyList<Polyline> polygons, Paint paint, bool nonZero)
        {
            var edges = new List<Edge>();
            float minY = float.MaxValue, maxY = float.MinValue;
            foreach (var poly in polygons)
            {
                var pts = poly.Points;
                for (int i = 0; i < pts.Length; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Length];
                    if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y)) continue;
                    if (a.Y == b.Y) continue;
                    edges.Add(new Edge(a, b));
                    minY = Math.Min(minY, Math.Min(a.Y, b.Y));
                    maxY = Math.Max(maxY, Math.Max(a.Y, b.Y));
                }
            }
            if (edges.Count == 0) return;
            edges.Sort((p, q) => p.YTop.CompareTo(q.YTop));

            int rowStart = Math.Max(0, (int)Math.Floor(minY));
            int rowEnd = Math.Min(Height - 1, (int)Math.Ceiling(maxY));
            var cover = new float[Width + 1];
            var crossings = new List<(float x, int dir)>();
            var active = new List<Edge>();
            int next = 0;
            const float weight = 1f / SubRows;

            for (int row = rowStart; row <= rowEnd; row++)
            {
                Array.Clear(cover, 0, cover.Length);
                int touchedMin = Width, touchedMax = -1;
                for (int k = 0; k < SubRows; k++)
                {
                    float sy = row + (k + 0.5f) / SubRows;
                    while (next < edges.Count && edges[next].YTop <= sy) active.Add(edges[next++]);
                    active.RemoveAll(e => e.YBottom <= sy);
                    crossings.Clear();
                    foreach (var e in active)
                        if (sy >= e.YTop && sy < e.YBottom)
                            crossings.Add((e.XAtTop + (sy - e.YTop) * e.Slope, e.Direction));
                    if (crossings.Count < 2) continue;
                    crossings.Sort((p, q) => p.x.CompareTo(q.x));
                    int winding = 0;
                    for (int i = 0; i < crossings.Count - 1; i++)
                    {
                        winding += nonZero ? crossings[i].dir : 1;
                        bool inside = nonZero ? winding != 0 : (winding & 1) == 1;
                        if (!inside) continue;
                        float xa = Math.Max(0, crossings[i].x), xb = Math.Min(Width, crossings[i + 1].x);
                        if (xb <= xa) continue;
                        AddSpan(cover, xa, xb, weight);
                        touchedMin = Math.Min(touchedMin, (int)xa);
                        touchedMax = Math.Max(touchedMax, Math.Min(Width - 1, (int)xb));
                    }
                }
                for (int x = Math.Max(0, touchedMin); x <= touchedMax; x++)
                {
                    float c = Math.Min(cover[x], 1f);
                    if (c <= 0) continue;
                    var src = paint.At(x + 0.5f, row + 0.5f) * c;
                    int i = (row * Width + x) * 4;
                    float keep = 1f - src.W;
                    _px[i] = src.X + _px[i] * keep;
                    _px[i + 1] = src.Y + _px[i + 1] * keep;
                    _px[i + 2] = src.Z + _px[i + 2] * keep;
                    _px[i + 3] = src.W + _px[i + 3] * keep;
                }
            }
        }

        private static void AddSpan(float[] cover, float xa, float xb, float weight)
        {
            int ia = (int)xa, ib = (int)xb;
            if (ia == ib)
            {
                cover[ia] += (xb - xa) * weight;
                return;
            }
            cover[ia] += (ia + 1 - xa) * weight;
            for (int j = ia + 1; j < ib; j++) cover[j] += weight;
            if (ib < cover.Length) cover[ib] += (xb - ib) * weight;
        }

        /// <summary>The canvas as 8-bit RGBA, not premultiplied, shrunk by a whole <paramref name="factor"/> (averaged).</summary>
        public byte[] ToRgba8(int factor = 1)
        {
            var pixels = factor > 1 ? Resampler.Area(_px, Width, Height, Width / factor, Height / factor) : _px;
            return Resampler.ToBytes(pixels);
        }
    }

    /// <summary>Wide lines as polygons: each segment a quad, each join a miter (limit 4, as SVG's) or a bevel past it.</summary>
    public static class Stroker
    {
        public const float MiterLimit = 4f;

        /// <summary>
        /// The pieces of the stroke of <paramref name="line"/>, all wound the same way, to be filled together with the
        /// non-zero rule: where pieces overlap the stroke is painted once. Ends are butt, as ImageSharp's solid pen drew them.
        /// </summary>
        public static List<Polyline> Stroke(Polyline line, float width)
        {
            var pieces = new List<Polyline>();
            float hw = width / 2f;
            var pts = new List<Vector2>();
            foreach (var p in line.Points)
                if (pts.Count == 0 || Vector2.DistanceSquared(pts[^1], p) > 1e-10f) pts.Add(p);
            bool closed = line.Closed && pts.Count > 2;
            if (closed && Vector2.DistanceSquared(pts[0], pts[^1]) <= 1e-10f) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 2) return pieces;

            int segments = closed ? pts.Count : pts.Count - 1;
            for (int i = 0; i < segments; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                var n = Normal(a, b) * hw;
                pieces.Add(Oriented(new[] { a + n, b + n, b - n, a - n }));
            }

            int firstJoin = closed ? 0 : 1, lastJoin = closed ? pts.Count - 1 : pts.Count - 2;
            for (int i = firstJoin; i <= lastJoin; i++)
            {
                var prev = pts[(i - 1 + pts.Count) % pts.Count];
                var v = pts[i];
                var next = pts[(i + 1) % pts.Count];
                var join = Join(prev, v, next, hw);
                if (join != null) pieces.Add(Oriented(join));
            }
            return pieces;
        }

        private static Vector2 Normal(Vector2 a, Vector2 b)
        {
            var d = Vector2.Normalize(b - a);
            return new Vector2(-d.Y, d.X);
        }

        private static Vector2[]? Join(Vector2 prev, Vector2 v, Vector2 next, float hw)
        {
            var d0 = Vector2.Normalize(v - prev);
            var d1 = Vector2.Normalize(next - v);
            float cross = d0.X * d1.Y - d0.Y * d1.X;
            if (Math.Abs(cross) < 1e-6f) return null; // straight on (or back on itself: the quads cover it)
            float side = cross > 0 ? -1f : 1f;         // the outer side of the turn
            var n0 = new Vector2(-d0.Y, d0.X) * side;
            var n1 = new Vector2(-d1.Y, d1.X) * side;
            var a = v + n0 * hw;
            var b = v + n1 * hw;
            var bisector = n0 + n1;
            float len = bisector.Length();
            if (len < 1e-6f) return new[] { v, a, b };
            bisector /= len;
            float cosHalf = Vector2.Dot(bisector, n0);
            if (cosHalf <= 1e-6f || 1f / cosHalf > MiterLimit) return new[] { v, a, b };
            return new[] { v, a, v + bisector * (hw / cosHalf), b };
        }

        internal static double SignedArea(Vector2[] polygon)
        {
            // In double and relative to the first point: in float, at a few thousand pixels (a 1024 sprite supersampled)
            // each product loses its last unit, and a thin join's sign came out wrong.
            double area = 0;
            var o = polygon[0];
            for (int i = 1; i + 1 < polygon.Length; i++)
            {
                double px = polygon[i].X - o.X, py = polygon[i].Y - o.Y;
                double qx = polygon[i + 1].X - o.X, qy = polygon[i + 1].Y - o.Y;
                area += px * qy - qx * py;
            }
            return area / 2;
        }

        private static Polyline Oriented(Vector2[] polygon)
        {
            if (SignedArea(polygon) < 0) Array.Reverse(polygon);
            return new Polyline(polygon, true);
        }
    }

    /// <summary>Resizing by area: each output pixel is the average of the source pixels it covers, fractions weighted.</summary>
    public static class Resampler
    {
        /// <summary>Premultiplied float RGBA from 8-bit RGBA.</summary>
        public static float[] FromBytes(byte[] rgba)
        {
            var px = new float[rgba.Length];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                float a = rgba[i + 3] / 255f;
                px[i] = rgba[i] / 255f * a;
                px[i + 1] = rgba[i + 1] / 255f * a;
                px[i + 2] = rgba[i + 2] / 255f * a;
                px[i + 3] = a;
            }
            return px;
        }

        /// <summary>8-bit RGBA, not premultiplied, from premultiplied floats.</summary>
        public static byte[] ToBytes(float[] px)
        {
            var bytes = new byte[px.Length];
            for (int i = 0; i < px.Length; i += 4)
            {
                float a = Math.Clamp(px[i + 3], 0f, 1f);
                bytes[i + 3] = (byte)Math.Round(a * 255f);
                if (a <= 0) continue;
                bytes[i] = (byte)Math.Round(Math.Clamp(px[i] / a, 0f, 1f) * 255f);
                bytes[i + 1] = (byte)Math.Round(Math.Clamp(px[i + 1] / a, 0f, 1f) * 255f);
                bytes[i + 2] = (byte)Math.Round(Math.Clamp(px[i + 2] / a, 0f, 1f) * 255f);
            }
            return bytes;
        }

        /// <summary>8-bit RGBA from sw x sh to dw x dh, averaged premultiplied (a transparent pixel adds no colour).</summary>
        public static byte[] AreaBytes(byte[] src, int sw, int sh, int dw, int dh)
        {
            // The horizontal pass straight from the bytes, premultiplying as it reads: the image is never in floats whole.
            var columns = Weights(sw, dw);
            var tmp = new float[Size(dw, sh)];
            const float unit = 1f / 255f;
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < dw; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    foreach (var (index, w) in columns[x])
                    {
                        int s = (y * sw + index) * 4;
                        float alpha = src[s + 3] * unit;
                        float wa = w * alpha * unit;
                        r += src[s] * wa; g += src[s + 1] * wa; b += src[s + 2] * wa; a += alpha * w;
                    }
                    int t = (y * dw + x) * 4;
                    tmp[t] = r; tmp[t + 1] = g; tmp[t + 2] = b; tmp[t + 3] = a;
                }
            }
            return ToBytes(Vertical(tmp, sh, dw, dh));
        }

        /// <summary>Premultiplied RGBA from sw x sh to dw x dh: separable, a horizontal pass then a vertical one.</summary>
        public static float[] Area(float[] src, int sw, int sh, int dw, int dh)
            => Vertical(Horizontal(sw, sh, dw, (s, i) => src[i + s]), sh, dw, dh);

        private static int Size(int w, int h)
        {
            long n = (long)w * h * 4;
            if (w <= 0 || h <= 0 || n > int.MaxValue) throw new ArgumentException($"{w}x{h} is not a size this resize takes");
            return (int)n;
        }

        // The horizontal pass reads the source through 'channel' (channel 0..3, index of the pixel's first byte), so a byte
        // image is shrunk without being turned into floats whole first.
        private static float[] Horizontal(int sw, int sh, int dw, Func<int, int, float> channel)
        {
            var columns = Weights(sw, dw);
            var tmp = new float[Size(dw, sh)];
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < dw; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    foreach (var (index, w) in columns[x])
                    {
                        int s = (y * sw + index) * 4;
                        r += channel(0, s) * w; g += channel(1, s) * w; b += channel(2, s) * w; a += channel(3, s) * w;
                    }
                    int t = (y * dw + x) * 4;
                    tmp[t] = r; tmp[t + 1] = g; tmp[t + 2] = b; tmp[t + 3] = a;
                }
            }
            return tmp;
        }

        private static float[] Vertical(float[] tmp, int sh, int dw, int dh)
        {
            var rows = Weights(sh, dh);
            var dst = new float[Size(dw, dh)];
            for (int y = 0; y < dh; y++)
            {
                for (int x = 0; x < dw; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    foreach (var (index, w) in rows[y])
                    {
                        int s = (index * dw + x) * 4;
                        r += tmp[s] * w; g += tmp[s + 1] * w; b += tmp[s + 2] * w; a += tmp[s + 3] * w;
                    }
                    int t = (y * dw + x) * 4;
                    dst[t] = r; dst[t + 1] = g; dst[t + 2] = b; dst[t + 3] = a;
                }
            }
            return dst;
        }

        // For each output index, the source indices it covers and their weights (summing to 1). Shrinking averages the
        // covered span; growing (not used: captures and sprites only shrink) picks the source pixel under the centre.
        private static List<(int index, float weight)>[] Weights(int source, int target)
        {
            var result = new List<(int, float)>[target];
            double scale = (double)source / target;
            for (int i = 0; i < target; i++)
            {
                var list = new List<(int, float)>();
                if (scale <= 1)
                {
                    list.Add((Math.Min(source - 1, (int)((i + 0.5) * scale)), 1f));
                }
                else
                {
                    double start = i * scale, end = (i + 1) * scale;
                    for (int s = (int)start; s < Math.Min(source, (int)Math.Ceiling(end)); s++)
                    {
                        double w = Math.Min(end, s + 1) - Math.Max(start, s);
                        if (w > 0) list.Add((s, (float)(w / scale)));
                    }
                }
                result[i] = list;
            }
            return result;
        }
    }

    /// <summary>
    /// PNG and JPEG in and out, through StbImageSharp and StbImageWriteSharp (public domain ports of stb_image and
    /// stb_image_write). Only PNG and JPEG are ever decoded: the bytes are checked for one of the two before the decoder is
    /// called, since stb_image also reads BMP, GIF, PSD, TGA, HDR and PIC, and a capture never arrives as one of those.
    /// </summary>
    public static class Codecs
    {
        /// <summary>The largest side a capture may have: far above any screen, far below an allocation that fails.</summary>
        public const int MaxSide = 16384;

        /// <summary>
        /// The most pixels a capture may have: an 8K screen (7680x4320, 33 million) fits. A side bound alone let 16384x16384
        /// through, a gigabyte decoded and four more as floats.
        /// </summary>
        public const long MaxPixels = 40_000_000;

        public static (byte[] rgba, int width, int height) DecodePngOrJpeg(byte[] bytes)
        {
            bool png = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                       && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
            bool jpeg = bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
            if (!png && !jpeg)
            {
                var head = Convert.ToHexString(bytes, 0, Math.Min(8, bytes.Length));
                throw new NotSupportedException(
                    $"The image is neither PNG nor JPEG (it starts with 0x{head}); captures are decoded only in those two formats.");
            }
            ImageInfo? info;
            using (var stream = new MemoryStream(bytes, writable: false))
                info = ImageInfo.FromStream(stream);
            if (info is not ImageInfo i || i.Width <= 0 || i.Height <= 0)
                throw new NotSupportedException($"The {(png ? "PNG" : "JPEG")}'s header cannot be read, or describes an image too large to decode.");
            if (i.Width > MaxSide || i.Height > MaxSide || (long)i.Width * i.Height > MaxPixels)
                throw new NotSupportedException(
                    $"The image is {i.Width}x{i.Height}; captures are at most {MaxSide} on a side and {MaxPixels / 1_000_000} million pixels.");
            ImageResult image;
            try { image = ImageResult.FromMemory(bytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new NotSupportedException($"The {(png ? "PNG" : "JPEG")} could not be decoded: {e.Message}");
            }
            return (image.Data, image.Width, image.Height);
        }

        public static byte[] EncodePng(byte[] rgba, int width, int height)
        {
            using var stream = new MemoryStream();
            new ImageWriter().WritePng(rgba, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, stream);
            return stream.ToArray();
        }

        /// <summary>JPEG at <paramref name="quality"/> (1..100); the alpha channel is not written.</summary>
        public static byte[] EncodeJpeg(byte[] rgba, int width, int height, int quality)
        {
            using var stream = new MemoryStream();
            new ImageWriter().WriteJpg(rgba, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, stream, Math.Clamp(quality, 1, 100));
            return stream.ToArray();
        }
    }
}
