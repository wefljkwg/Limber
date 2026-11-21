using System;
using System.Numerics;

namespace Limber.BodyRig;

/// <summary>
/// A collider's solid shape: a core (a line for a capsule, a box for a box) grown by a radius. A box's core is the
/// box less its rounded corners, so the box itself is exactly its size. Everything that collides measures with
/// <see cref="Gap(Vector3, out Vector3, out Vector3)"/>: the signed distance from the core (below 0 inside a box's
/// core), the core's nearest point, and the way out.
/// </summary>
public readonly struct Shape
{
    public readonly Vector3 A, B;       // capsule: the core line's ends; box: both the centre
    public readonly float R;            // capsule: radius; box: corner rounding
    public readonly bool Box;
    public readonly Vector3 U, V, W;    // box: its own axes (unit)
    public readonly Vector3 Half;       // box: half the core's size along U, V, W
    /// <summary>What kind of solid a "box" really is: 0 a box; 1 cylinder (Half: radius, half height); 2 tube (outer
    /// radius, half height, half the wall); 3 ring (its circle's radius; R is how thick); 4 cone (bottom radius, half
    /// height, top radius); 5 egg (its three radii); 6 dome (radius; flat side down); 7 wedge (a box cut corner to
    /// corner: a ramp). All along its own up axis (V). They're measured like a box everywhere (Box is true).</summary>
    public readonly byte Kind;

    public Shape(Vector3 a, Vector3 b, float r)
    {
        A = a;
        B = b;
        R = r;
        Box = false;
        U = Vector3.UnitX;
        V = Vector3.UnitY;
        W = Vector3.UnitZ;
        Half = Vector3.Zero;
    }

    public Shape(Vector3 centre, Vector3 u, Vector3 v, Vector3 w, Vector3 half, float r)
    {
        A = B = centre;
        R = r;
        Box = true;
        U = u;
        V = v;
        W = w;
        Half = Vector3.Max(half, Vector3.Zero);
    }

    private Shape(Vector3 centre, Vector3 u, Vector3 v, Vector3 w, Vector3 half, float r, byte kind) : this(centre, u, v, w, half, r)
    {
        Kind = kind;
    }

    /// <summary>One of the other solids (see <see cref="Kind"/>), of full size <paramref name="size"/>: width (across),
    /// height (along its up axis) and a third measure (tube: wall thickness; cone: the top's width; egg, wedge: depth).</summary>
    public static Shape Of(int kind, Vector3 centre, Quaternion rotation, Vector3 size, float round)
    {
        if (kind <= 0 || kind > 7)
            return BoxOf(centre, rotation, size, round);
        var u = Vector3.Transform(Vector3.UnitX, rotation);
        var v = Vector3.Transform(Vector3.UnitY, rotation);
        var w = Vector3.Transform(Vector3.UnitZ, rotation);
        float rad = MathF.Max(size.X * 0.5f, 0.001f), h = MathF.Max(size.Y * 0.5f, 0.001f);
        Vector3 half;
        float r;
        switch (kind)
        {
            case 1:
                r = MathF.Min(round, MathF.Min(rad, h) * 0.5f);
                half = new Vector3(rad - r, h - r, 0f);
                break;
            case 2:
            {
                float hw = Math.Clamp(size.Z * 0.5f, 0.001f, rad * 0.5f);
                r = MathF.Min(round, MathF.Min(hw, h) * 0.5f);
                half = new Vector3(rad - r, h - r, hw - r);
                break;
            }
            case 3:
                r = MathF.Min(h, rad * 0.5f);
                half = new Vector3(rad - r, 0f, 0f);
                break;
            case 4:
                r = MathF.Min(round, MathF.Min(rad, h) * 0.3f);
                half = new Vector3(rad - r, h - r, MathF.Max(Math.Clamp(size.Z * 0.5f, 0f, 20f) - r, 0f));
                break;
            case 5:
            {
                var radii = Vector3.Max(size * 0.5f, new Vector3(0.001f));
                r = MathF.Min(round, MathF.Min(radii.X, MathF.Min(radii.Y, radii.Z)) * 0.5f);
                half = radii - new Vector3(r);
                break;
            }
            case 6:
                r = MathF.Min(round, rad * 0.3f);
                half = new Vector3(rad - r, 0f, 0f);
                break;
            default:
            {
                var b = Vector3.Max(size * 0.5f, new Vector3(0.001f));
                r = MathF.Min(round, MathF.Min(b.X, MathF.Min(b.Y, b.Z)) * 0.5f);
                half = b - new Vector3(r);
                break;
            }
        }
        return new Shape(centre, u, v, w, half, r, (byte)kind);
    }

    // Signed distance from the core of one of the other solids, in its own axes.
    private float Local(float x, float y, float z)
    {
        float q = MathF.Sqrt(x * x + z * z);
        switch (Kind)
        {
            case 1:
            {
                float dx = q - Half.X, dy = MathF.Abs(y) - Half.Y;
                return MathF.Min(MathF.Max(dx, dy), 0f) + MathF.Sqrt(MathF.Max(dx, 0f) * MathF.Max(dx, 0f) + MathF.Max(dy, 0f) * MathF.Max(dy, 0f));
            }
            case 2:
            {
                float dx = MathF.Abs(q - (Half.X - Half.Z)) - Half.Z, dy = MathF.Abs(y) - Half.Y;
                return MathF.Min(MathF.Max(dx, dy), 0f) + MathF.Sqrt(MathF.Max(dx, 0f) * MathF.Max(dx, 0f) + MathF.Max(dy, 0f) * MathF.Max(dy, 0f));
            }
            case 3:
            {
                float dx = q - Half.X;
                return MathF.Sqrt(dx * dx + y * y);
            }
            case 4:
            {
                float r1 = Half.X, r2 = Half.Z, he = Half.Y;
                float k2x = r2 - r1, k2y = 2f * he;
                float cax = q - MathF.Min(q, y < 0f ? r1 : r2), cay = MathF.Abs(y) - he;
                float t = Math.Clamp(((r2 - q) * k2x + (he - y) * k2y) / (k2x * k2x + k2y * k2y), 0f, 1f);
                float cbx = q - r2 + k2x * t, cby = y - he + k2y * t;
                float s = cbx < 0f && cay < 0f ? -1f : 1f;
                return s * MathF.Sqrt(MathF.Min(cax * cax + cay * cay, cbx * cbx + cby * cby));
            }
            case 5:
            {
                float ax = x / Half.X, ay = y / Half.Y, az = z / Half.Z;
                float k0 = MathF.Sqrt(ax * ax + ay * ay + az * az);
                if (k0 < 1e-5f)
                    return -MathF.Min(Half.X, MathF.Min(Half.Y, Half.Z));
                float bx = ax / Half.X, by = ay / Half.Y, bz = az / Half.Z;
                float k1 = MathF.Sqrt(bx * bx + by * by + bz * bz);
                return k0 * (k0 - 1f) / MathF.Max(k1, 1e-6f);
            }
            case 6:
            {
                float ball = MathF.Sqrt(q * q + y * y) - Half.X;
                if (y >= 0f)
                    return ball;
                // under the flat side: to the disc
                float dx = q - Half.X;
                return dx > 0f ? MathF.Sqrt(dx * dx + y * y) : MathF.Max(-y, ball);
            }
            default:
            {
                float ox = MathF.Abs(x) - Half.X, oy = MathF.Abs(y) - Half.Y, oz = MathF.Abs(z) - Half.Z;
                float mx = MathF.Max(ox, 0f), my = MathF.Max(oy, 0f), mz = MathF.Max(oz, 0f);
                float box = MathF.Sqrt(mx * mx + my * my + mz * mz) + MathF.Min(MathF.Max(ox, MathF.Max(oy, oz)), 0f);
                // the slope: from the top of one side down to the bottom of the other
                float len = MathF.Sqrt(Half.X * Half.X + Half.Y * Half.Y);
                float slope = len > 1e-6f ? (x * Half.Y + y * Half.X) / len : 0f;
                return MathF.Max(box, slope);
            }
        }
    }

    /// <summary>A box of full size <paramref name="size"/> (along the frame's x, y, z), corners rounded by <paramref name="round"/>.</summary>
    public static Shape BoxOf(Vector3 centre, Quaternion rotation, Vector3 size, float round)
    {
        var half = Vector3.Max(size * 0.5f, new Vector3(0.0005f));
        float r = MathF.Min(round, MathF.Min(half.X, MathF.Min(half.Y, half.Z)) * 0.5f);
        return new Shape(centre, Vector3.Transform(Vector3.UnitX, rotation), Vector3.Transform(Vector3.UnitY, rotation),
            Vector3.Transform(Vector3.UnitZ, rotation), half - new Vector3(r), r);
    }

    public Shape WithRadius(float r) => Box ? new Shape(A, U, V, W, Half, r, Kind) : new Shape(A, B, r);

    /// <summary>The same shape moved by <paramref name="point"/> (e.g. world to model space), sizes scaled by <paramref name="scale"/>.</summary>
    public Shape Moved(Func<Vector3, Vector3> point, float scale)
    {
        if (!Box)
            return new Shape(point(A), point(B), R * scale);
        var at = A;
        var c = point(at);
        Vector3 Axis(Vector3 a)
        {
            var d = point(at + a) - c;
            return d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : a;
        }
        return new Shape(c, Axis(U), Axis(V), Axis(W), Half * scale, R * scale, Kind);
    }

    /// <summary>The line it lies along (a box: none, both ends its centre).</summary>
    public bool HasLength => !Box && (B - A).LengthSquared() > 1e-12f;

    /// <summary>
    /// Signed distance from the core: how far <paramref name="p"/> is from it, below 0 inside a box's core (by how
    /// deep). <paramref name="core"/> is its nearest point on the core (on a face, from inside) and
    /// <paramref name="normal"/> the way out (zero when it can't be told: right on a capsule's line).
    /// </summary>
    public float Gap(Vector3 p, out Vector3 core, out Vector3 normal)
    {
        if (!Box)
        {
            core = Closest(A, B, p);
            var d = p - core;
            float len = d.Length();
            normal = len > 1e-9f ? d / len : Vector3.Zero;
            return len;
        }
        var q = p - A;
        float x = Vector3.Dot(q, U), y = Vector3.Dot(q, V), z = Vector3.Dot(q, W);
        if (Kind != 0)
        {
            // (the way out: the distance's slope, measured at four points round it)
            const float E = 0.0005f;
            float dist = Local(x, y, z);
            float f1 = Local(x + E, y - E, z - E), f2 = Local(x - E, y - E, z + E), f3 = Local(x - E, y + E, z - E), f4 = Local(x + E, y + E, z + E);
            var g = U * (f1 - f2 - f3 + f4) + V * (-f1 - f2 + f3 + f4) + W * (-f1 + f2 - f3 + f4);
            float gl = g.Length();
            normal = gl > 1e-9f ? g / gl : Vector3.Zero;
            core = p - normal * dist;
            return dist;
        }
        float ox = MathF.Abs(x) - Half.X, oy = MathF.Abs(y) - Half.Y, oz = MathF.Abs(z) - Half.Z;
        if (ox > 0f || oy > 0f || oz > 0f)
        {
            float cx = Math.Clamp(x, -Half.X, Half.X), cy = Math.Clamp(y, -Half.Y, Half.Y), cz = Math.Clamp(z, -Half.Z, Half.Z);
            core = A + U * cx + V * cy + W * cz;
            var d = p - core;
            float len = d.Length();
            normal = len > 1e-9f ? d / len : Vector3.Zero;
            return len;
        }
        // Inside: out through the nearest face.
        if (ox >= oy && ox >= oz)
        {
            normal = U * (x >= 0f ? 1f : -1f);
            core = p + normal * -ox;
            return ox;
        }
        if (oy >= oz)
        {
            normal = V * (y >= 0f ? 1f : -1f);
            core = p + normal * -oy;
            return oy;
        }
        normal = W * (z >= 0f ? 1f : -1f);
        core = p + normal * -oz;
        return oz;
    }

    public float Gap(Vector3 p) => Gap(p, out _, out _);

    /// <summary>How far along <paramref name="dir"/> (unit) <paramref name="p"/> has to go to be <paramref name="radius"/>
    /// clear of the core (0 if it already is).</summary>
    public float Exit(Vector3 p, Vector3 dir, float radius)
    {
        if (Gap(p) >= radius)
            return 0f;
        float hi = MathF.Max(radius, 0.005f);
        float limit = 2f * (Half.X + Half.Y + Half.Z) + (B - A).Length() + radius * 4f + 0.05f;
        while (Gap(p + dir * hi) < radius)
        {
            hi *= 2f;
            if (hi > limit)
                return hi;
        }
        float lo = hi * 0.5f;
        if (Gap(p + dir * lo) >= radius)
            lo = 0f;
        for (int i = 0; i < 14; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if (Gap(p + dir * mid) >= radius)
                hi = mid;
            else
                lo = mid;
        }
        return hi;
    }

    /// <summary>The nearest point of the core along a capsule's line, as a fraction (0..1); a box: 0.5 (always "along its side").</summary>
    public float Along(Vector3 p)
    {
        if (Box)
            return 0.5f;
        var ab = B - A;
        float len2 = ab.LengthSquared();
        return len2 > 1e-12f ? Vector3.Dot(p - A, ab) / len2 : 0f;
    }

    /// <summary>Takes the part of <paramref name="v"/> along a capsule's line out (a box: unchanged).</summary>
    public Vector3 Across(Vector3 v)
    {
        if (Box)
            return v;
        var ab = B - A;
        float len2 = ab.LengthSquared();
        return len2 > 1e-12f ? v - ab * (Vector3.Dot(v, ab) / len2) : v;
    }

    /// <summary>The smallest of its sizes (a capsule: its radius; a box: half its thinnest side).</summary>
    public float Thickness => !Box ? R : Kind switch
    {
        1 => MathF.Min(Half.X, Half.Y) + R,
        2 => MathF.Min(Half.Z, Half.Y) + R,
        3 => R,
        4 => MathF.Min(MathF.Max(Half.X, Half.Z), Half.Y) + R,
        6 => Half.X * 0.5f + R,
        _ => MathF.Min(Half.X, MathF.Min(Half.Y, Half.Z)) + R,
    };

    public static Vector3 Closest(Vector3 a, Vector3 b, Vector3 p)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-12f)
            return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f);
        return a + ab * t;
    }
}
