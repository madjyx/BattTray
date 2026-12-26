using System;
using System.Runtime.InteropServices;

namespace BattTray
{
    /// <summary>
    /// Renders crisp, native Windows 11-style monochrome Fluent system tray icons
    /// (Mouse, Keyboard, Headset, Controller, Earbuds, Generic Wireless) paired with
    /// a minimal color-coded battery bar (or compact percentage).
    /// Pure 4x supersampled SDF rasterizer into 32-bit premultiplied ARGB DIB -> HICON.
    /// </summary>
    internal static class TrayIcons
    {
        private struct Color4
        {
            public float R, G, B, A;
            public Color4(byte r, byte g, byte b, byte a = 255)
            {
                R = r / 255f; G = g / 255f; B = b / 255f; A = a / 255f;
            }
        }

        public static IntPtr CreateIcon(PeripheralState state, bool lightTaskbar, bool numberMode, int size)
        {
            if (size < 16) size = 16;
            if (size > 64) size = 64;

            const int ss = 4;
            int w = size * ss;
            int h = size * ss;
            float[] rBuf = new float[w * h];
            float[] gBuf = new float[w * h];
            float[] bBuf = new float[w * h];
            float[] aBuf = new float[w * h];

            byte baseInk = lightTaskbar ? (byte)28 : (byte)242;
            byte glyphAlpha = state.Online ? (byte)245 : (byte)115;
            Color4 ink = new Color4(baseInk, baseInk, baseInk, glyphAlpha);
            Color4 track = lightTaskbar ? new Color4(28, 28, 28, 60) : new Color4(255, 255, 255, 62);
            Color4 accent = PickBatteryColor(state, lightTaskbar);

            if (numberMode && state.DisplayPercent >= 0)
            {
                RenderNumberMode(w, h, rBuf, gBuf, bBuf, aBuf, state, ink, track, accent);
            }
            else
            {
                switch (state.Kind)
                {
                    case PeripheralKind.Mouse:
                        DrawMouseGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                    case PeripheralKind.Keyboard:
                        DrawKeyboardGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                    case PeripheralKind.Headset:
                        DrawHeadsetGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                    case PeripheralKind.Controller:
                        DrawControllerGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                    case PeripheralKind.Earbuds:
                        DrawEarbudsGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                    default:
                        DrawGenericGlyph(w, h, rBuf, gBuf, bBuf, aBuf, ink);
                        break;
                }

                DrawBatteryBar(w, h, rBuf, gBuf, bBuf, aBuf, state, track, accent);

                if (state.Online && state.Charging)
                    DrawChargingDot(w, h, rBuf, gBuf, bBuf, aBuf, accent);
            }

            byte[] pixels = new byte[size * size * 4];
            float inv = 1f / (ss * ss);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float sr = 0, sg = 0, sb = 0, sa = 0;
                    for (int sy = 0; sy < ss; sy++)
                    {
                        int row = (y * ss + sy) * w + x * ss;
                        for (int sx = 0; sx < ss; sx++)
                        {
                            int idx = row + sx;
                            sr += rBuf[idx]; sg += gBuf[idx]; sb += bBuf[idx]; sa += aBuf[idx];
                        }
                    }
                    sr *= inv; sg *= inv; sb *= inv; sa *= inv;
                    int dst = (y * size + x) * 4;
                    pixels[dst + 0] = ToByte(sb);
                    pixels[dst + 1] = ToByte(sg);
                    pixels[dst + 2] = ToByte(sr);
                    pixels[dst + 3] = ToByte(sa);
                }
            }

            return BuildHIconFromBgra(size, pixels);
        }

        private static Color4 PickBatteryColor(PeripheralState s, bool lightTaskbar)
        {
            int p = s.DisplayPercent;
            if (!s.Online || p < 0)
                return lightTaskbar ? new Color4(120, 120, 120, 150) : new Color4(165, 165, 165, 140);
            if (s.Charging)
                return lightTaskbar ? new Color4(0, 120, 212) : new Color4(77, 166, 255);
            if (p <= 15)
                return lightTaskbar ? new Color4(210, 45, 45) : new Color4(248, 92, 92);
            if (p <= 30)
                return lightTaskbar ? new Color4(212, 130, 0) : new Color4(247, 178, 52);
            return lightTaskbar ? new Color4(16, 137, 62) : new Color4(76, 209, 138);
        }

        private static void BlendPixel(int idx, float[] rB, float[] gB, float[] bB, float[] aB, Color4 c, float cov)
        {
            float sa = c.A * cov;
            if (sa <= 0.001f) return;
            float inv = 1f - sa;
            rB[idx] = c.R * sa + rB[idx] * inv;
            gB[idx] = c.G * sa + gB[idx] * inv;
            bB[idx] = c.B * sa + bB[idx] * inv;
            aB[idx] = sa + aB[idx] * inv;
        }

        private static float SmoothStep(float d, float aa)
        {
            float t = (0.5f - d / aa);
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t * t * (3f - 2f * t);
        }

        private static float SdRoundBox(float px, float py, float cx, float cy, float hx, float hy, float r)
        {
            float qx = Math.Abs(px - cx) - hx + r;
            float qy = Math.Abs(py - cy) - hy + r;
            float ox = Math.Max(qx, 0f);
            float oy = Math.Max(qy, 0f);
            return (float)Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f) - r;
        }

        private static float SdSegment(float px, float py, float ax, float ay, float bx, float by)
        {
            float pax = px - ax, pay = py - ay;
            float bax = bx - ax, bay = by - ay;
            float denom = bax * bax + bay * bay;
            float h = denom > 1e-6f ? Math.Max(0f, Math.Min(1f, (pax * bax + pay * bay) / denom)) : 0f;
            float dx = pax - bax * h, dy = pay - bay * h;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        private static float SdCircle(float px, float py, float cx, float cy, float r)
        {
            float dx = px - cx, dy = py - cy;
            return (float)Math.Sqrt(dx * dx + dy * dy) - r;
        }

        // Smooth minimum for organic Fluent controller silhouette
        private static float SmoothMin(float a, float b, float k)
        {
            float h = Math.Max(k - Math.Abs(a - b), 0f) / k;
            return Math.Min(a, b) - h * h * k * 0.25f;
        }

        // 1. Mouse
        private static void DrawMouseGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float stroke = 0.072f, aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float body = Math.Abs(SdRoundBox(nx, ny, 0.50f, 0.40f, 0.23f, 0.32f, 0.21f)) - stroke * 0.55f;
                    float wheel = SdSegment(nx, ny, 0.50f, 0.21f, 0.50f, 0.34f) - stroke * 0.52f;
                    float cov = SmoothStep(Math.Min(body, wheel), aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        // 2. Keyboard
        private static void DrawKeyboardGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float stroke = 0.068f, aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float frame = Math.Abs(SdRoundBox(nx, ny, 0.50f, 0.42f, 0.43f, 0.25f, 0.09f)) - stroke * 0.52f;
                    float k1 = SdRoundBox(nx, ny, 0.24f, 0.34f, 0.042f, 0.036f, 0.015f);
                    float k2 = SdRoundBox(nx, ny, 0.41f, 0.34f, 0.042f, 0.036f, 0.015f);
                    float k3 = SdRoundBox(nx, ny, 0.59f, 0.34f, 0.042f, 0.036f, 0.015f);
                    float k4 = SdRoundBox(nx, ny, 0.76f, 0.34f, 0.042f, 0.036f, 0.015f);
                    float sp = SdRoundBox(nx, ny, 0.50f, 0.51f, 0.21f, 0.034f, 0.015f);
                    float d = Math.Min(frame, Math.Min(sp, Math.Min(Math.Min(k1, k2), Math.Min(k3, k4))));
                    float cov = SmoothStep(d, aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        // 3. Headset
        private static void DrawHeadsetGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float stroke = 0.072f, aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float dx = nx - 0.50f, dy = ny - 0.44f;
                    float arc;
                    if (dy <= 0.04f)
                        arc = Math.Abs((float)Math.Sqrt(dx * dx + dy * dy) - 0.34f) - stroke * 0.52f;
                    else
                        arc = Math.Min(
                            SdCircle(nx, ny, 0.16f, 0.48f, stroke * 0.52f),
                            SdCircle(nx, ny, 0.84f, 0.48f, stroke * 0.52f));
                    float cupL = SdRoundBox(nx, ny, 0.21f, 0.54f, 0.095f, 0.16f, 0.065f);
                    float cupR = SdRoundBox(nx, ny, 0.79f, 0.54f, 0.095f, 0.16f, 0.065f);
                    float cov = SmoothStep(Math.Min(arc, Math.Min(cupL, cupR)), aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        // 4. Controller / Gamepad (Xbox / PlayStation Fluent outline + D-pad & ABXY buttons)
        private static void DrawControllerGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float stroke = 0.068f, aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    // Smooth sculpted gamepad silhouette: center bridge + angled left & right grips
                    float bridge = SdRoundBox(nx, ny, 0.50f, 0.36f, 0.28f, 0.16f, 0.12f);
                    float gripL = SdSegment(nx, ny, 0.26f, 0.32f, 0.16f, 0.58f) - 0.115f;
                    float gripR = SdSegment(nx, ny, 0.74f, 0.32f, 0.84f, 0.58f) - 0.115f;
                    float shell = SmoothMin(bridge, Math.Min(gripL, gripR), 0.08f);
                    float outline = Math.Abs(shell) - stroke * 0.52f;

                    // Crisp mini D-pad cross on left
                    float dH = SdSegment(nx, ny, 0.26f, 0.36f, 0.40f, 0.36f) - 0.028f;
                    float dV = SdSegment(nx, ny, 0.33f, 0.29f, 0.33f, 0.43f) - 0.028f;
                    // Crisp twin ABXY dots on right
                    float b1 = SdCircle(nx, ny, 0.65f, 0.31f, 0.038f);
                    float b2 = SdCircle(nx, ny, 0.72f, 0.40f, 0.038f);

                    float d = Math.Min(outline, Math.Min(Math.Min(dH, dV), Math.Min(b1, b2)));
                    float cov = SmoothStep(d, aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        // 5. Earbuds (twin wireless buds + slim stems)
        private static void DrawEarbudsGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float headL = SdCircle(nx, ny, 0.30f, 0.28f, 0.14f);
                    float stemL = SdSegment(nx, ny, 0.34f, 0.34f, 0.34f, 0.66f) - 0.052f;
                    float headR = SdCircle(nx, ny, 0.70f, 0.28f, 0.14f);
                    float stemR = SdSegment(nx, ny, 0.66f, 0.34f, 0.66f, 0.66f) - 0.052f;
                    float d = Math.Min(Math.Min(headL, stemL), Math.Min(headR, stemR));
                    float cov = SmoothStep(d, aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        // 6. Generic Wireless Battery Device
        private static void DrawGenericGlyph(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 ink)
        {
            float stroke = 0.068f, aa = 1.6f / w;
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float body = Math.Abs(SdRoundBox(nx, ny, 0.47f, 0.41f, 0.32f, 0.20f, 0.07f)) - stroke * 0.52f;
                    float tip = SdRoundBox(nx, ny, 0.85f, 0.41f, 0.04f, 0.09f, 0.025f);
                    float cov = SmoothStep(Math.Min(body, tip), aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, ink, cov);
                }
            }
        }

        private static void DrawBatteryBar(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB,
            PeripheralState state, Color4 track, Color4 accent)
        {
            float aa = 1.6f / w;
            float barY = 0.88f, barHx = 0.42f, barHy = 0.072f, barR = 0.062f;

            int p = state.DisplayPercent;
            float frac = p < 0 ? 0f : Math.Max(0.08f, Math.Min(1f, p / 100f));
            float left = 0.50f - barHx;
            float fillW = (barHx * 2f) * frac;
            float fillCx = left + fillW * 0.5f;
            float fillHx = fillW * 0.5f;

            for (int y = (int)(h * 0.75f); y < h; y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float dTrack = SdRoundBox(nx, ny, 0.50f, barY, barHx, barHy, barR);
                    float covTrack = SmoothStep(dTrack, aa);
                    if (covTrack > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, track, covTrack);

                    if (p >= 0)
                    {
                        float dFill = SdRoundBox(nx, ny, fillCx, barY, fillHx, barHy, Math.Min(barR, fillHx));
                        float covFill = SmoothStep(Math.Max(dFill, dTrack), aa);
                        if (covFill > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, accent, covFill);
                    }
                }
            }
        }

        private static void DrawChargingDot(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB, Color4 accent)
        {
            float aa = 1.6f / w;
            for (int y = 0; y < (int)(h * 0.40f); y++)
            {
                float ny = (y + 0.5f) / h;
                for (int x = (int)(w * 0.65f); x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float d = SdCircle(nx, ny, 0.85f, 0.14f, 0.095f);
                    float cov = SmoothStep(d, aa);
                    if (cov > 0f) BlendPixel(y * w + x, rB, gB, bB, aB, accent, cov);
                }
            }
        }

        private static readonly byte[,] DigitFont = new byte[10, 5]
        {
            { 0x7, 0x5, 0x5, 0x5, 0x7 }, { 0x2, 0x6, 0x2, 0x2, 0x7 },
            { 0x7, 0x1, 0x7, 0x4, 0x7 }, { 0x7, 0x1, 0x7, 0x1, 0x7 },
            { 0x5, 0x5, 0x7, 0x1, 0x1 }, { 0x7, 0x4, 0x7, 0x1, 0x7 },
            { 0x7, 0x4, 0x7, 0x5, 0x7 }, { 0x7, 0x1, 0x2, 0x2, 0x2 },
            { 0x7, 0x5, 0x7, 0x5, 0x7 }, { 0x7, 0x5, 0x7, 0x1, 0x7 }
        };

        private static void RenderNumberMode(int w, int h, float[] rB, float[] gB, float[] bB, float[] aB,
            PeripheralState state, Color4 ink, Color4 track, Color4 accent)
        {
            int p = state.DisplayPercent;
            string s = p.ToString();
            int digits = s.Length;
            float cellW = digits == 3 ? 0.074f : 0.115f;
            float cellH = digits == 3 ? 0.095f : 0.115f;
            float gap = digits == 3 ? 0.045f : 0.09f;
            float totalW = digits * (3f * cellW) + (digits - 1) * gap;
            float startX = 0.50f - totalW * 0.5f;
            float startY = 0.14f;

            for (int di = 0; di < digits; di++)
            {
                int val = s[di] - '0';
                if (val < 0 || val > 9) continue;
                float ox = startX + di * (3f * cellW + gap);
                for (int row = 0; row < 5; row++)
                {
                    byte mask = DigitFont[val, row];
                    for (int col = 0; col < 3; col++)
                    {
                        if ((mask & (1 << (2 - col))) == 0) continue;
                        float cx = ox + (col + 0.5f) * cellW;
                        float cy = startY + (row + 0.5f) * cellH;
                        int x0 = Math.Max(0, (int)((cx - cellW * 0.55f) * w));
                        int x1 = Math.Min(w - 1, (int)((cx + cellW * 0.55f) * w));
                        int y0 = Math.Max(0, (int)((cy - cellH * 0.55f) * h));
                        int y1 = Math.Min(h - 1, (int)((cy + cellH * 0.55f) * h));
                        for (int y = y0; y <= y1; y++)
                            for (int x = x0; x <= x1; x++)
                                BlendPixel(y * w + x, rB, gB, bB, aB, ink, 1f);
                    }
                }
            }

            DrawBatteryBar(w, h, rB, gB, bB, aB, state, track, accent);
        }

        private static byte ToByte(float v)
        {
            int i = (int)(v * 255f + 0.5f);
            if (i < 0) return 0;
            if (i > 255) return 255;
            return (byte)i;
        }

        private static IntPtr BuildHIconFromBgra(int size, byte[] bgra)
        {
            var hdr = new NativeWin32.BITMAPV5HEADER
            {
                bV5Size = (uint)Marshal.SizeOf(typeof(NativeWin32.BITMAPV5HEADER)),
                bV5Width = size,
                bV5Height = -size,
                bV5Planes = 1,
                bV5BitCount = 32,
                bV5Compression = 3,
                bV5RedMask = 0x00FF0000,
                bV5GreenMask = 0x0000FF00,
                bV5BlueMask = 0x000000FF,
                bV5AlphaMask = 0xFF000000
            };

            IntPtr hdc = NativeWin32.GetDC(IntPtr.Zero);
            IntPtr bits;
            IntPtr hbmColor = NativeWin32.CreateDIBSection(hdc, ref hdr, 0, out bits, IntPtr.Zero, 0);
            NativeWin32.ReleaseDC(IntPtr.Zero, hdc);

            if (hbmColor == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;
            Marshal.Copy(bgra, 0, bits, bgra.Length);

            IntPtr hbmMask = NativeWin32.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            var ii = new NativeWin32.ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmColor = hbmColor,
                hbmMask = hbmMask
            };
            IntPtr hIcon = NativeWin32.CreateIconIndirect(ref ii);
            NativeWin32.DeleteObject(hbmColor);
            NativeWin32.DeleteObject(hbmMask);
            return hIcon;
        }
    }
}
