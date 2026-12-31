// Required Notice: Copyright (c) 2026 Bluremind (https://github.com/Bluremind/ScreenShift)
// Free for personal use under the ScreenShift Personal Use License (see LICENSE). Any other use needs a paid license (COMMERCIAL.md).
//
// ScreenShift: moves the Windows picture off the dead strips of a damaged panel.
// The desktop is placed inside the part of the panel that still shows an image
// (Windows 10 virtual modes via SetDisplayConfig); the dead strips stay black.
//
//   ScreenShift.exe                  calibrate with the arrow keys, Enter applies (auto-revert in 20 s unless kept)
//   ScreenShift.exe --reset          remove the shift (all displays, or one with --display=N)
//   ScreenShift.exe --apply          re-apply saved shifts without asking (all displays, or one with --display=N)
//   ScreenShift.exe --display=N      target a specific display by 1-based number, device name, or name substring
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ScreenShift
{
    // UI language: Russian when Windows is set to Russian, English otherwise. `--lang=en|ru` overrides.
    public static class L
    {
        public static bool Russian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        public static string T(string ru, string en) { return Russian ? ru : en; }
        public static string Caption { get { return T("Сдвиг экрана", "Screen Shift"); } }
    }

    public static class Native
    {
        [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
        [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref uint numPaths, byte[] paths, ref uint numModes, byte[] modes, IntPtr topology);
        [DllImport("user32.dll")] public static extern int SetDisplayConfig(uint numPaths, byte[] paths, uint numModes, byte[] modes, uint flags);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(byte[] requestPacket);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettingsEx(string device, int modeNum, ref DEVMODE mode, int flags);

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_SHOWWINDOW = 0x0040;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
    }

    /// <summary>Snapshot of one active display path in a Windows CCD configuration.</summary>
    public class DisplayInfo
    {
        public int Index;
        public int PathIndex;
        public int SourceModeIndex;
        public int TargetModeIndex;
        public int DesktopImageIndex;
        public string Id;
        public string GdiName;
        public string Name;
        public bool IsCloned;
        public bool IsRotated90;
        public Size Panel;
        public Size Desktop;
        public Point Position;
        public Size PathSource;
        public Rectangle Region;

        public bool IsPrimary { get { return Position == Point.Empty; } }
        public bool IsIdentity
        {
            get { return Desktop == Panel && PathSource == Panel && Region == new Rectangle(Point.Empty, Panel); }
        }
        public Rectangle DesktopBounds { get { return new Rectangle(Position, Desktop); } }
        public Rectangle PanelBounds { get { return new Rectangle(Position, Panel); } }
        public string Label
        {
            get { return string.Format("{0} ({1}×{2})", Name, Panel.Width, Panel.Height); }
        }
    }

    /// <summary>Raw CCD configuration of all active displays (virtual-mode aware layout).</summary>
    public class DisplayConfig
    {
        const uint QDC_ONLY_ACTIVE_PATHS = 0x2, QDC_VIRTUAL_MODE_AWARE = 0x10;
        public const uint SDC_USE_DATABASE_CURRENT = 0xF, SDC_USE_SUPPLIED = 0x20, SDC_VALIDATE = 0x40,
            SDC_APPLY = 0x80, SDC_SAVE_TO_DATABASE = 0x200, SDC_VIRTUAL_MODE_AWARE = 0x8000;
        public const int PathSize = 72, ModeSize = 64;
        public const int SourceMode = 1, TargetMode = 2, DesktopImage = 3;
        const int InvalidModeIdx = 0xFFFF;
        const uint OutputTechInternal = 0x80000000u, OutputTechLvds = 6u, OutputTechDpEmbedded = 11u, OutputTechUdiEmbedded = 13u;

        byte[] paths, modes;
        uint numPaths, numModes;
        DisplayInfo[] displays;

        /// <summary>All active virtual-mode-capable displays, ordered deterministically.</summary>
        public DisplayInfo[] Displays { get { return displays; } }

        // Single-display convenience properties kept for backwards compatibility.
        public Size Panel { get { return displays[0].Panel; } }
        public Size Desktop { get { return displays[0].Desktop; } }
        public Size PathSource { get { return displays[0].PathSource; } }
        public Rectangle Region { get { return displays[0].Region; } }
        public bool IsIdentity { get { return displays[0].IsIdentity; } }

        /// <summary>Queries the live Windows CCD topology for all active displays.</summary>
        public static DisplayConfig Query()
        {
            const uint flags = QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE;
            uint np, nm;
            Check(Native.GetDisplayConfigBufferSizes(flags, out np, out nm), "GetDisplayConfigBufferSizes");
            var paths = new byte[np * PathSize];
            var modes = new byte[nm * ModeSize];
            Check(Native.QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero), "QueryDisplayConfig");
            return FromRaw(paths, np, modes, nm, true);
        }

        /// <summary>Builds a DisplayConfig from raw CCD buffers (also used by unit tests without touching hardware).</summary>
        public static DisplayConfig FromRaw(byte[] paths, uint numPaths, byte[] modes, uint numModes, bool queryDeviceInfo)
        {
            var c = new DisplayConfig
            {
                paths = (byte[])paths.Clone(),
                modes = (byte[])modes.Clone(),
                numPaths = numPaths,
                numModes = numModes,
            };
            c.ParseDisplays(queryDeviceInfo, null);
            if (c.displays.Length == 0)
                throw new Exception(L.T(
                    "Не найдено ни одного активного экрана с поддержкой виртуальных режимов.",
                    "No active display supporting virtual modes was found."));
            return c;
        }

        void ParseDisplays(bool queryDeviceInfo, DisplayInfo[] existing)
        {
            var list = new List<DisplayInfo>();
            var srcCounts = new Dictionary<int, int>();

            for (int p = 0; p < numPaths; p++)
            {
                int po = p * PathSize;
                uint srcModeField = BitConverter.ToUInt32(paths, po + 12);
                uint tgtModeField = BitConverter.ToUInt32(paths, po + 32);
                int sIdx = (int)((srcModeField >> 16) & 0xFFFF);
                int dIdx = (int)(tgtModeField & 0xFFFF);
                int tIdx = (int)((tgtModeField >> 16) & 0xFFFF);

                if (sIdx == InvalidModeIdx || tIdx == InvalidModeIdx || dIdx == InvalidModeIdx) continue;
                if (sIdx >= numModes || tIdx >= numModes || dIdx >= numModes) continue;
                if (GetMode(sIdx * ModeSize) != SourceMode ||
                    GetMode(tIdx * ModeSize) != TargetMode ||
                    GetMode(dIdx * ModeSize) != DesktopImage) continue;

                int count;
                srcCounts.TryGetValue(sIdx, out count);
                srcCounts[sIdx] = count + 1;

                uint rotation = BitConverter.ToUInt32(paths, po + 40);
                bool rot90 = rotation == 2 || rotation == 4;
                int activeW = GetMode(tIdx * ModeSize + 40);
                int activeH = GetMode(tIdx * ModeSize + 44);
                Size panel = rot90 ? new Size(activeH, activeW) : new Size(activeW, activeH);
                Size desktop = new Size(GetMode(sIdx * ModeSize + 16), GetMode(sIdx * ModeSize + 20));
                Point pos = new Point(GetMode(sIdx * ModeSize + 28), GetMode(sIdx * ModeSize + 32));
                int io = dIdx * ModeSize + 16;
                Size pathSource = new Size(GetMode(io), GetMode(io + 4));
                Rectangle region = Rectangle.FromLTRB(GetMode(io + 8), GetMode(io + 12), GetMode(io + 16), GetMode(io + 20));

                string gdiName = null, friendly = null, devPath = null;
                if (existing != null)
                {
                    foreach (DisplayInfo prev in existing)
                    {
                        if (prev.PathIndex == p)
                        {
                            gdiName = prev.GdiName;
                            friendly = prev.Name;
                            devPath = prev.Id;
                            break;
                        }
                    }
                }
                else if (queryDeviceInfo)
                {
                    long srcAdapter = BitConverter.ToInt64(paths, po);
                    uint srcId = BitConverter.ToUInt32(paths, po + 8);
                    long tgtAdapter = BitConverter.ToInt64(paths, po + 20);
                    uint tgtId = BitConverter.ToUInt32(paths, po + 28);
                    uint outputTech = BitConverter.ToUInt32(paths, po + 36);
                    gdiName = QuerySourceGdiName(srcAdapter, srcId);
                    QueryTargetNames(tgtAdapter, tgtId, out friendly, out devPath);
                    friendly = FormatDisplayName(friendly, gdiName, outputTech, p);
                    devPath = SanitizeId(!string.IsNullOrEmpty(devPath) ? devPath : (!string.IsNullOrEmpty(gdiName) ? gdiName : ("TARGET_" + tgtId)));
                }
                else
                {
                    uint tgtId = BitConverter.ToUInt32(paths, po + 28);
                    gdiName = @"\\.\DISPLAY" + (p + 1);
                    friendly = "DISPLAY" + (p + 1);
                    devPath = "TARGET_" + tgtId;
                }

                list.Add(new DisplayInfo
                {
                    PathIndex = p,
                    SourceModeIndex = sIdx,
                    TargetModeIndex = tIdx,
                    DesktopImageIndex = dIdx,
                    Id = devPath,
                    GdiName = gdiName ?? "",
                    Name = friendly ?? ("DISPLAY" + (p + 1)),
                    IsRotated90 = rot90,
                    Panel = panel,
                    Desktop = desktop,
                    Position = pos,
                    PathSource = pathSource,
                    Region = region,
                });
            }

            foreach (DisplayInfo d in list)
                d.IsCloned = srcCounts[d.SourceModeIndex] > 1;

            list.Sort(CompareDisplays);
            for (int i = 0; i < list.Count; i++) list[i].Index = i;
            displays = list.ToArray();
        }

        static int CompareDisplays(DisplayInfo a, DisplayInfo b)
        {
            int na = ParseDisplayNumber(a.GdiName), nb = ParseDisplayNumber(b.GdiName);
            if (na != nb) return na.CompareTo(nb);
            if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
            if (a.Position.X != b.Position.X) return a.Position.X.CompareTo(b.Position.X);
            if (a.Position.Y != b.Position.Y) return a.Position.Y.CompareTo(b.Position.Y);
            return a.PathIndex.CompareTo(b.PathIndex);
        }

        static int ParseDisplayNumber(string gdiName)
        {
            if (string.IsNullOrEmpty(gdiName)) return int.MaxValue;
            int end = gdiName.Length;
            int start = end;
            while (start > 0 && char.IsDigit(gdiName[start - 1])) start--;
            int n;
            return start < end && int.TryParse(gdiName.Substring(start), out n) ? n : int.MaxValue;
        }

        static string QuerySourceGdiName(long adapterId, uint sourceId)
        {
            var packet = new byte[84];
            BitConverter.GetBytes(1).CopyTo(packet, 0);
            BitConverter.GetBytes(84).CopyTo(packet, 4);
            BitConverter.GetBytes(adapterId).CopyTo(packet, 8);
            BitConverter.GetBytes(sourceId).CopyTo(packet, 16);
            if (Native.DisplayConfigGetDeviceInfo(packet) != 0) return "";
            return ReadUnicodeZ(packet, 20, 64);
        }

        static void QueryTargetNames(long adapterId, uint targetId, out string friendly, out string devicePath)
        {
            friendly = "";
            devicePath = "";
            var packet = new byte[420];
            BitConverter.GetBytes(2).CopyTo(packet, 0);
            BitConverter.GetBytes(420).CopyTo(packet, 4);
            BitConverter.GetBytes(adapterId).CopyTo(packet, 8);
            BitConverter.GetBytes(targetId).CopyTo(packet, 16);
            if (Native.DisplayConfigGetDeviceInfo(packet) != 0) return;
            friendly = ReadUnicodeZ(packet, 36, 128);
            devicePath = ReadUnicodeZ(packet, 164, 256);
        }

        static string ReadUnicodeZ(byte[] buf, int offset, int byteCount)
        {
            string s = Encoding.Unicode.GetString(buf, offset, byteCount);
            int nul = s.IndexOf('\0');
            return (nul >= 0 ? s.Substring(0, nul) : s).Trim();
        }

        static string FormatDisplayName(string friendly, string gdiName, uint outputTech, int pathIndex)
        {
            if (!string.IsNullOrEmpty(friendly)) return friendly;
            if (outputTech == OutputTechInternal || outputTech == OutputTechLvds ||
                outputTech == OutputTechDpEmbedded || outputTech == OutputTechUdiEmbedded)
                return L.T("Встроенный экран", "Built-in display");
            if (!string.IsNullOrEmpty(gdiName))
            {
                string shortName = gdiName.StartsWith(@"\\.\") ? gdiName.Substring(4) : gdiName;
                return shortName;
            }
            return L.T("Экран ", "Display ") + (pathIndex + 1);
        }

        /// <summary>Normalizes a monitor device path into a whitespace-free stable settings key.</summary>
        public static string SanitizeId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            var sb = new StringBuilder(id.Length);
            foreach (char ch in id.Trim())
                sb.Append(char.IsWhiteSpace(ch) ? '_' : ch);
            return sb.ToString();
        }

        int GetMode(int offset) { return BitConverter.ToInt32(modes, offset); }
        void SetMode(int offset, int value) { BitConverter.GetBytes(value).CopyTo(modes, offset); }

        /// <summary>Finds a display by 1-based number, GDI device name, stable ID, or friendly name substring.</summary>
        public int FindDisplay(string selector)
        {
            if (string.IsNullOrEmpty(selector)) return -1;
            string s = selector.Trim();
            int num;
            if (int.TryParse(s, out num))
                return num >= 1 && num <= displays.Length ? num - 1 : -1;

            for (int i = 0; i < displays.Length; i++)
            {
                DisplayInfo d = displays[i];
                if (string.Equals(d.Id, s, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d.GdiName, s, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d.GdiName, @"\\.\" + s, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            for (int i = 0; i < displays.Length; i++)
            {
                if (displays[i].Name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0)
                    return i;
            }
            return -1;
        }

        /// <summary>Returns the display containing the given virtual-screen point, falling back to primary.</summary>
        public int DisplayAtPoint(Point pt)
        {
            for (int i = 0; i < displays.Length; i++)
                if (displays[i].DesktopBounds.Contains(pt)) return i;
            for (int i = 0; i < displays.Length; i++)
                if (displays[i].IsPrimary) return i;
            return 0;
        }

        /// <summary>Single-display compatibility overload: updates display 0.</summary>
        public DisplayConfig With(Size desktop, Rectangle region) { return With(0, desktop, region); }

        /// <summary>Returns a copy with the specified display's desktop size and panel region updated.</summary>
        public DisplayConfig With(int displayIndex, Size desktop, Rectangle region)
        {
            DisplayInfo target = displays[displayIndex];
            var c = new DisplayConfig
            {
                paths = (byte[])paths.Clone(),
                modes = (byte[])modes.Clone(),
                numPaths = numPaths,
                numModes = numModes,
            };

            // Collect unique source modes so neighbor positions can be repacked when desktop size changes.
            var uniqueSrcIndices = new List<int>();
            var uniqueRects = new List<Rectangle>();
            int changedSrcPos = -1;
            for (int i = 0; i < displays.Length; i++)
            {
                int si = displays[i].SourceModeIndex;
                if (uniqueSrcIndices.Contains(si)) continue;
                if (si == target.SourceModeIndex) changedSrcPos = uniqueSrcIndices.Count;
                uniqueSrcIndices.Add(si);
                uniqueRects.Add(new Rectangle(
                    c.GetMode(si * ModeSize + 28),
                    c.GetMode(si * ModeSize + 32),
                    c.GetMode(si * ModeSize + 16),
                    c.GetMode(si * ModeSize + 20)));
            }

            if (changedSrcPos >= 0 && uniqueRects[changedSrcPos].Size != desktop)
            {
                Rectangle[] packed = RepackPositions(uniqueRects.ToArray(), changedSrcPos, desktop);
                for (int i = 0; i < uniqueSrcIndices.Count; i++)
                {
                    int si = uniqueSrcIndices[i];
                    c.SetMode(si * ModeSize + 16, packed[i].Width);
                    c.SetMode(si * ModeSize + 20, packed[i].Height);
                    c.SetMode(si * ModeSize + 28, packed[i].X);
                    c.SetMode(si * ModeSize + 32, packed[i].Y);
                }
                // Keep clone peers' DesktopImageClip within the updated shared SourceMode bounds.
                if (target.IsCloned)
                {
                    for (int i = 0; i < displays.Length; i++)
                    {
                        if (i == displayIndex || displays[i].SourceModeIndex != target.SourceModeIndex) continue;
                        int peerIo = displays[i].DesktopImageIndex * ModeSize + 16;
                        c.SetMode(peerIo + 24, 0);
                        c.SetMode(peerIo + 28, 0);
                        c.SetMode(peerIo + 32, desktop.Width);
                        c.SetMode(peerIo + 36, desktop.Height);
                    }
                }
            }
            else
            {
                c.SetMode(target.SourceModeIndex * ModeSize + 16, desktop.Width);
                c.SetMode(target.SourceModeIndex * ModeSize + 20, desktop.Height);
            }

            Size panel = target.Panel;
            int o = target.DesktopImageIndex * ModeSize + 16;
            c.SetMode(o, panel.Width);
            c.SetMode(o + 4, panel.Height);
            c.SetMode(o + 8, region.Left);
            c.SetMode(o + 12, region.Top);
            c.SetMode(o + 16, region.Right);
            c.SetMode(o + 20, region.Bottom);
            c.SetMode(o + 24, 0);
            c.SetMode(o + 28, 0);
            c.SetMode(o + 32, desktop.Width);
            c.SetMode(o + 36, desktop.Height);

            c.ParseDisplays(false, displays);
            return c;
        }

        /// <summary>
        /// Repacks neighbor SourceMode rectangles when one display changes desktop resolution (e.g., Crisp mode),
        /// preventing gaps or overlaps that cause SetDisplayConfig to reject the topology while keeping primary at (0, 0).
        /// </summary>
        public static Rectangle[] RepackPositions(Rectangle[] rects, int changedIndex, Size newSize)
        {
            var result = (Rectangle[])rects.Clone();
            Rectangle oldRect = rects[changedIndex];
            int dx = newSize.Width - oldRect.Width;
            int dy = newSize.Height - oldRect.Height;
            if (dx == 0 && dy == 0) return result;

            int primaryIdx = -1;
            for (int i = 0; i < rects.Length; i++)
                if (rects[i].Location == Point.Empty) { primaryIdx = i; break; }

            result[changedIndex] = new Rectangle(oldRect.Location, newSize);

            // Shift monitors connected to the right edge of oldRect along X.
            if (dx != 0)
            {
                var rightSet = new bool[rects.Length];
                for (int i = 0; i < rects.Length; i++)
                    if (i != changedIndex && rects[i].Left >= oldRect.Right && OverlapsY(rects[i], oldRect))
                        rightSet[i] = true;
                PropagateSide(rects, rightSet, changedIndex, true, oldRect.Right);
                for (int i = 0; i < rects.Length; i++)
                    if (rightSet[i]) result[i].Offset(dx, 0);
            }

            // Shift monitors connected to the bottom edge of oldRect along Y.
            if (dy != 0)
            {
                var bottomSet = new bool[rects.Length];
                for (int i = 0; i < rects.Length; i++)
                    if (i != changedIndex && rects[i].Top >= oldRect.Bottom && OverlapsX(rects[i], oldRect))
                        bottomSet[i] = true;
                PropagateSide(rects, bottomSet, changedIndex, false, oldRect.Bottom);
                for (int i = 0; i < rects.Length; i++)
                    if (bottomSet[i]) result[i].Offset(0, dy);
            }

            // Re-establish edge contact if shrinking pulled the edge past an offset neighbor.
            Rectangle newRect = result[changedIndex];
            if (dy < 0)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    if (i == changedIndex || !OverlapsY(rects[i], oldRect)) continue;
                    bool adjX = result[i].Left == newRect.Right || result[i].Right == newRect.Left;
                    if (adjX && result[i].Top >= newRect.Bottom)
                        result[i].Y = Math.Max(newRect.Top, newRect.Bottom - result[i].Height);
                }
            }
            if (dx < 0)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    if (i == changedIndex || !OverlapsX(rects[i], oldRect)) continue;
                    bool adjY = result[i].Top == newRect.Bottom || result[i].Bottom == newRect.Top;
                    if (adjY && result[i].Left >= newRect.Right)
                        result[i].X = Math.Max(newRect.Left, newRect.Right - result[i].Width);
                }
            }

            // Normalize so the primary display stays anchored at (0, 0).
            if (primaryIdx >= 0 && result[primaryIdx].Location != Point.Empty)
            {
                int ox = result[primaryIdx].X, oy = result[primaryIdx].Y;
                for (int i = 0; i < result.Length; i++)
                    result[i].Offset(-ox, -oy);
            }
            return result;
        }

        static void PropagateSide(Rectangle[] rects, bool[] set, int skipIndex, bool horizontal, int boundary)
        {
            bool added = true;
            while (added)
            {
                added = false;
                for (int j = 0; j < rects.Length; j++)
                {
                    if (j == skipIndex || set[j]) continue;
                    if (horizontal ? rects[j].Left < boundary : rects[j].Top < boundary) continue;
                    for (int i = 0; i < rects.Length; i++)
                    {
                        if (!set[i]) continue;
                        if (TouchesEdge(rects[i], rects[j])) { set[j] = true; added = true; break; }
                    }
                }
            }
        }

        static bool OverlapsX(Rectangle a, Rectangle b) { return a.Left < b.Right && a.Right > b.Left; }
        static bool OverlapsY(Rectangle a, Rectangle b) { return a.Top < b.Bottom && a.Bottom > b.Top; }
        static bool TouchesEdge(Rectangle a, Rectangle b)
        {
            return ((a.Right == b.Left || b.Right == a.Left) && OverlapsY(a, b)) ||
                   ((a.Bottom == b.Top || b.Bottom == a.Top) && OverlapsX(a, b));
        }

        public DisplayConfig Identity() { return WithIdentity(0); }

        /// <summary>Returns a copy with the specified display reset to full-panel identity.</summary>
        public DisplayConfig WithIdentity(int displayIndex)
        {
            Size panel = displays[displayIndex].Panel;
            return With(displayIndex, panel, new Rectangle(Point.Empty, panel));
        }

        /// <summary>Returns a copy with every shifted display reset to full-panel identity.</summary>
        public DisplayConfig WithAllIdentity()
        {
            DisplayConfig next = this;
            for (int i = 0; i < next.displays.Length; i++)
                if (!next.displays[i].IsIdentity)
                    next = next.WithIdentity(i);
            return next;
        }

        public int Apply(uint flags)
        {
            return Native.SetDisplayConfig(numPaths, paths, numModes, modes, SDC_USE_SUPPLIED | SDC_VIRTUAL_MODE_AWARE | flags);
        }

        public static int ApplyDatabase()
        {
            return Native.SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_USE_DATABASE_CURRENT);
        }

        public static void Check(int rc, string what)
        {
            if (rc != 0) throw new Exception(what + L.T(": код ошибки ", ": error code ") + rc + ".");
        }
    }

    /// <summary>Saved per-display shift configuration.</summary>
    public struct ShiftSettings
    {
        public int CutLeft, CutTop, CutRight, CutBottom;
        public bool Crisp;

        public ShiftSettings(int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp)
        {
            CutLeft = cutLeft;
            CutTop = cutTop;
            CutRight = cutRight;
            CutBottom = cutBottom;
            Crisp = crisp;
        }
    }

    /// <summary>Reads and writes per-display shift settings while staying compatible with v1.1 and v1.2 files.</summary>
    public static class SettingsStore
    {
        public const string LegacyKey = "";

        /// <summary>Parses settings text (legacy 3/5-token format or multi-monitor 6-token lines).</summary>
        public static Dictionary<string, ShiftSettings> Parse(string text)
        {
            var map = new Dictionary<string, ShiftSettings>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text)) return map;

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            // Legacy single-display files may have been split across whitespace.
            if (lines.Length == 1)
            {
                string[] single = lines[0].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                ShiftSettings legacy;
                if ((single.Length == 3 || single.Length == 5) && TryParseLegacy(single, out legacy))
                {
                    map[LegacyKey] = legacy;
                    return map;
                }
            }
            else
            {
                string[] allTokens = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                ShiftSettings legacy;
                if ((allTokens.Length == 3 || allTokens.Length == 5) && TryParseLegacy(allTokens, out legacy))
                {
                    map[LegacyKey] = legacy;
                    return map;
                }
            }

            foreach (string rawLine in lines)
            {
                string[] parts = rawLine.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 6) continue;
                int l, t, r, b;
                if (!int.TryParse(parts[1], out l) || !int.TryParse(parts[2], out t) ||
                    !int.TryParse(parts[3], out r) || !int.TryParse(parts[4], out b)) continue;
                string mode = parts[5];
                if (l < 0 || t < 0 || r < 0 || b < 0 || (mode != "crisp" && mode != "fill")) continue;
                map[parts[0]] = new ShiftSettings(l, t, r, b, mode == "crisp");
            }
            return map;
        }

        static bool TryParseLegacy(string[] parts, out ShiftSettings settings)
        {
            settings = new ShiftSettings();
            int l, t = 0, r = 0, b;
            string mode;
            if (parts.Length == 3)
            {
                if (!int.TryParse(parts[0], out l) || !int.TryParse(parts[1], out b)) return false;
                mode = parts[2];
            }
            else if (parts.Length == 5)
            {
                if (!int.TryParse(parts[0], out l) || !int.TryParse(parts[1], out t) ||
                    !int.TryParse(parts[2], out r) || !int.TryParse(parts[3], out b)) return false;
                mode = parts[4];
            }
            else return false;
            if (l < 0 || t < 0 || r < 0 || b < 0 || (mode != "crisp" && mode != "fill")) return false;
            settings = new ShiftSettings(l, t, r, b, mode == "crisp");
            return true;
        }

        /// <summary>Looks up saved settings for a display, falling back to legacy settings when appropriate.</summary>
        public static bool TryGetForDisplay(Dictionary<string, ShiftSettings> map, DisplayInfo display, int totalDisplays, out ShiftSettings settings)
        {
            if (map.TryGetValue(display.Id, out settings)) return true;
            if (!string.IsNullOrEmpty(display.GdiName) && map.TryGetValue(display.GdiName, out settings)) return true;
            if (map.TryGetValue(LegacyKey, out settings) && (totalDisplays == 1 || display.IsPrimary)) return true;
            settings = new ShiftSettings();
            return false;
        }

        /// <summary>Serializes all keyed display settings to text.</summary>
        public static string Serialize(Dictionary<string, ShiftSettings> map)
        {
            var sb = new StringBuilder();
            var keys = new List<string>(map.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                ShiftSettings s = map[key];
                sb.AppendFormat("{0} {1} {2} {3} {4} {5}\n",
                    key, s.CutLeft, s.CutTop, s.CutRight, s.CutBottom, s.Crisp ? "crisp" : "fill");
            }
            return sb.ToString();
        }

        public static Dictionary<string, ShiftSettings> Load(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, ShiftSettings>(StringComparer.OrdinalIgnoreCase);
            return Parse(File.ReadAllText(path));
        }

        static void MigrateLegacy(Dictionary<string, ShiftSettings> map, DisplayInfo[] displays)
        {
            ShiftSettings legacy;
            if (!map.TryGetValue(LegacyKey, out legacy)) return;
            map.Remove(LegacyKey);
            if (displays == null || displays.Length == 0) return;
            DisplayInfo owner = displays[0];
            for (int i = 0; i < displays.Length; i++)
                if (displays[i].IsPrimary) { owner = displays[i]; break; }
            if (!map.ContainsKey(owner.Id))
                map[owner.Id] = legacy;
        }

        public static void SaveDisplay(string path, string displayId, ShiftSettings settings, DisplayInfo[] displays)
        {
            var map = Load(path);
            MigrateLegacy(map, displays);
            map[DisplayConfig.SanitizeId(displayId)] = settings;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, Serialize(map));
        }

        public static void RemoveDisplay(string path, string displayId, DisplayInfo[] displays)
        {
            if (!File.Exists(path)) return;
            var map = Load(path);
            MigrateLegacy(map, displays);
            map.Remove(DisplayConfig.SanitizeId(displayId));
            if (map.Count == 0) File.Delete(path);
            else File.WriteAllText(path, Serialize(map));
        }
    }

    public static class Planner
    {
        // Kept for backwards compatibility with unit tests that inject deterministic modes via reflection.
        static List<Size> crispModes = null;
        static readonly Dictionary<string, List<Size>> crispModesByDevice = new Dictionary<string, List<Size>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Standard modes with the panel's aspect ratio, largest first; these can be shown 1:1 without blur.</summary>
        public static List<Size> CrispModes(Size panel) { return CrispModes(panel, null); }

        /// <summary>Standard modes for the given GDI display device matching the panel's aspect ratio, largest first.</summary>
        public static List<Size> CrispModes(Size panel, string deviceName)
        {
            if (crispModes != null) return crispModes;
            string key = (deviceName ?? "") + "|" + panel.Width + "x" + panel.Height;
            List<Size> cached;
            if (crispModesByDevice.TryGetValue(key, out cached)) return cached;

            var list = new List<Size>();
            var dm = new Native.DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(Native.DEVMODE));
            string dev = string.IsNullOrEmpty(deviceName) ? null : deviceName;
            for (int i = 0; Native.EnumDisplaySettingsEx(dev, i, ref dm, 0); i++)
            {
                var s = new Size(dm.dmPelsWidth, dm.dmPelsHeight);
                if ((long)s.Width * panel.Height == (long)s.Height * panel.Width && s.Width <= panel.Width && !list.Contains(s))
                    list.Add(s);
            }
            list.Sort((a, b) => b.Width.CompareTo(a.Width));
            crispModesByDevice[key] = list;
            return list;
        }

        /// <summary>Computes desktop resolution and panel region for the given inward edge cuts.</summary>
        public static bool Plan(Size panel, int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp, out Size desktop, out Rectangle region)
        {
            return Plan(panel, null, cutLeft, cutTop, cutRight, cutBottom, crisp, out desktop, out region);
        }

        /// <summary>Computes desktop resolution and panel region for a specific display device and inward edge cuts.</summary>
        public static bool Plan(Size panel, string deviceName, int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp, out Size desktop, out Rectangle region)
        {
            desktop = Size.Empty;
            region = Rectangle.Empty;
            if (panel.Width <= 0 || panel.Height <= 0 || cutLeft < 0 || cutTop < 0 || cutRight < 0 || cutBottom < 0 ||
                (long)cutLeft + cutRight >= panel.Width || (long)cutTop + cutBottom >= panel.Height) return false;
            int vw = panel.Width - cutLeft - cutRight, vh = panel.Height - cutTop - cutBottom;
            if (crisp)
            {
                foreach (Size m in CrispModes(panel, deviceName))
                {
                    if (m.Width > vw || m.Height > vh) continue;
                    desktop = m;
                    region = new Rectangle(cutLeft + (vw - m.Width) / 2, cutTop + (vh - m.Height) / 2, m.Width, m.Height);
                    return true;
                }
                desktop = Size.Empty;
                region = Rectangle.Empty;
                return false;
            }
            double s = Math.Min((double)vw / panel.Width, (double)vh / panel.Height);
            int rw = (int)Math.Round(panel.Width * s), rh = (int)Math.Round(panel.Height * s);
            if (rw < 1 || rh < 1) return false;
            desktop = panel;
            region = new Rectangle(cutLeft + (vw - rw) / 2, cutTop + (vh - rh) / 2, rw, rh);
            return true;
        }
    }

    public class Overlay : Form
    {
        public int CutLeft, CutTop, CutRight, CutBottom;
        public bool Crisp;
        public int SwitchTarget { get; private set; }
        readonly Rectangle bounds;
        readonly Size panel;
        readonly string deviceName;
        readonly string displayHeader;
        readonly int displayIndex, displayCount;

        public Overlay(Size panel, int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp)
            : this(new Rectangle(Point.Empty, panel), null, null, 0, 1, cutLeft, cutTop, cutRight, cutBottom, crisp)
        {
        }

        public Overlay(Rectangle bounds, string deviceName, string displayHeader, int displayIndex, int displayCount,
            int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp)
        {
            this.bounds = bounds;
            this.panel = bounds.Size;
            this.deviceName = deviceName;
            this.displayHeader = displayHeader;
            this.displayIndex = displayIndex;
            this.displayCount = Math.Max(1, displayCount);
            SwitchTarget = -1;
            CutLeft = cutLeft;
            CutTop = cutTop;
            CutRight = cutRight;
            CutBottom = cutBottom;
            ClampCuts();
            Crisp = crisp;
            Text = L.Caption;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            TopMost = true;
            BackColor = Color.Black;
            DoubleBuffered = true;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Enforce exact physical pixel placement across monitors with differing DPI scales.
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, Native.SWP_SHOWWINDOW);
            Activate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Activate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Render(e.Graphics, panel, deviceName, displayHeader, CutLeft, CutTop, CutRight, CutBottom, Crisp);
        }

        public static void Render(Graphics g, Size panel, int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp)
        {
            Render(g, panel, null, null, cutLeft, cutTop, cutRight, cutBottom, crisp);
        }

        public static void Render(Graphics g, Size panel, string deviceName, string displayHeader, int cutLeft, int cutTop, int cutRight, int cutBottom, bool crisp)
        {
            int w = panel.Width, h = panel.Height, lineY = h - cutBottom, lineX = w - cutRight;
            Size desktop;
            Rectangle region;
            bool fits = Planner.Plan(panel, deviceName, cutLeft, cutTop, cutRight, cutBottom, crisp, out desktop, out region);

            g.Clear(Color.FromArgb(24, 24, 24));
            if (fits)
                using (var b = new SolidBrush(Color.FromArgb(30, 60, 42))) g.FillRectangle(b, region);
            using (var hatch = new HatchBrush(HatchStyle.WideDownwardDiagonal, Color.FromArgb(210, 50, 50), Color.FromArgb(70, 0, 0)))
            {
                g.FillRectangle(hatch, 0, 0, cutLeft, h);
                g.FillRectangle(hatch, lineX, 0, cutRight, h);
                g.FillRectangle(hatch, cutLeft, 0, lineX - cutLeft, cutTop);
                g.FillRectangle(hatch, cutLeft, lineY, lineX - cutLeft, cutBottom);
            }
            using (var yellow = new SolidBrush(Color.Yellow))
            {
                int thickness = Math.Min(8, Math.Min(lineX - cutLeft, lineY - cutTop));
                g.FillRectangle(yellow, cutLeft, cutTop, thickness, lineY - cutTop);
                g.FillRectangle(yellow, lineX - thickness, cutTop, thickness, lineY - cutTop);
                g.FillRectangle(yellow, cutLeft, cutTop, lineX - cutLeft, thickness);
                g.FillRectangle(yellow, cutLeft, lineY - thickness, lineX - cutLeft, thickness);
            }

            string mode = crisp
                ? (fits
                    ? string.Format(L.T("чётко, без сжатия (рабочий стол {0}×{1})", "crisp, 1:1 (desktop {0}×{1})"), desktop.Width, desktop.Height)
                    : L.T("чётко — не помещается, уменьшите полосы", "crisp — does not fit, reduce the strips"))
                : string.Format(L.T("вся картинка, сжата до {0:0.#}%", "fill, scaled to {0:0.#}%"), 100.0 * region.Width / w);
            string headerLine = string.IsNullOrEmpty(displayHeader) ? "" : (displayHeader + "\n\n");
            string body = headerLine + (L.Russian
                ? "Жёлтые линии — новые края картинки. Всё красное станет чёрным.\n" +
                  "← →  двигать левую линию      ↑ ↓  двигать нижнюю      Shift — быстрее\n" +
                  "Ctrl + ← →  двигать правую линию      Ctrl + ↑ ↓  двигать верхнюю\n" +
                  "Подведите каждую линию вплотную к чёрной полосе, но так, чтобы её ещё было видно.\n" +
                  "Если клавиши не действуют — щёлкните по экрану.\n\n" +
                  string.Format("Слева: {0} px   Сверху: {1} px   Справа: {2} px   Снизу: {3} px\n", cutLeft, cutTop, cutRight, cutBottom) +
                  "Tab — режим: " + mode + "\n\n" +
                  "Enter — применить      R — убрать сдвиг      Esc — выйти"
                : "Yellow lines are the new edges of the picture. Everything red will turn black.\n" +
                  "← →  move the left line      ↑ ↓  move the bottom line      Shift — faster\n" +
                  "Ctrl + ← →  move the right line      Ctrl + ↑ ↓  move the top line\n" +
                  "Place each line right next to the dead strip, but keep the strip itself out of view.\n" +
                  "If the keys do nothing, click on the screen.\n\n" +
                  string.Format("Left: {0} px   Top: {1} px   Right: {2} px   Bottom: {3} px\n", cutLeft, cutTop, cutRight, cutBottom) +
                  "Tab — mode: " + mode + "\n\n" +
                  "Enter — apply      R — remove the shift      Esc — exit");

            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var visible = new Rectangle(cutLeft + 8, cutTop + 8, lineX - cutLeft - 16, lineY - cutTop - 16);
            if (visible.Width <= 0 || visible.Height <= 0) return;
            using (var title = new Font("Segoe UI", h / 30f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var font = new Font("Segoe UI", h / 50f, GraphicsUnit.Pixel))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center })
            {
                SizeF ts = g.MeasureString(L.Caption, title, visible.Width, fmt);
                SizeF bs = g.MeasureString(body, font, visible.Width, fmt);
                float top = visible.Top + (visible.Height - ts.Height - bs.Height) / 2;
                g.DrawString(L.Caption, title, Brushes.White, new RectangleF(visible.Left, top, visible.Width, ts.Height), fmt);
                g.DrawString(body, font, Brushes.Gainsboro, new RectangleF(visible.Left, top + ts.Height, visible.Width, bs.Height + 4), fmt);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            int step = (keyData & Keys.Shift) != 0 ? 20 : 4;
            int maxX = Math.Max(0, panel.Width - Math.Min(640, panel.Width));
            int maxY = Math.Max(0, panel.Height - Math.Min(360, panel.Height));
            bool opposite = (keyData & Keys.Control) != 0;
            Keys code = keyData & Keys.KeyCode;

            if (displayCount > 1 && (keyData & (Keys.Control | Keys.Alt)) == 0)
            {
                if (code == Keys.Space)
                {
                    int delta = (keyData & Keys.Shift) != 0 ? -1 : 1;
                    SwitchTarget = (displayIndex + delta + displayCount) % displayCount;
                    DialogResult = DialogResult.Ignore;
                    return true;
                }
                if ((keyData & Keys.Shift) == 0)
                {
                    int digit = -1;
                    if (code >= Keys.D1 && code <= Keys.D9) digit = (int)(code - Keys.D1);
                    else if (code >= Keys.NumPad1 && code <= Keys.NumPad9) digit = (int)(code - Keys.NumPad1);
                    if (digit >= 0 && digit < displayCount && digit != displayIndex)
                    {
                        SwitchTarget = digit;
                        DialogResult = DialogResult.Ignore;
                        return true;
                    }
                }
            }

            switch (code)
            {
                case Keys.Left: if (opposite) CutRight = Math.Min(maxX - CutLeft, CutRight + step); else CutLeft -= step; break;
                case Keys.Right: if (opposite) CutRight -= step; else CutLeft = Math.Min(maxX - CutRight, CutLeft + step); break;
                case Keys.Up: if (opposite) CutTop -= step; else CutBottom = Math.Min(maxY - CutTop, CutBottom + step); break;
                case Keys.Down: if (opposite) CutTop = Math.Min(maxY - CutBottom, CutTop + step); else CutBottom -= step; break;
                case Keys.Tab: Crisp = !Crisp; break;
                case Keys.Enter: DialogResult = DialogResult.OK; return true;
                case Keys.R: DialogResult = DialogResult.Retry; return true;
                case Keys.Escape: DialogResult = DialogResult.Cancel; return true;
                default: return base.ProcessCmdKey(ref msg, keyData);
            }
            ClampCuts();
            Invalidate();
            return true;
        }

        void ClampCuts()
        {
            // Keep enough room for calibration text, without the old one-third-per-edge limit.
            int maxX = Math.Max(0, panel.Width - Math.Min(640, panel.Width));
            int maxY = Math.Max(0, panel.Height - Math.Min(360, panel.Height));
            CutRight = Math.Max(0, Math.Min(maxX, CutRight));
            CutLeft = Math.Max(0, Math.Min(maxX - CutRight, CutLeft));
            CutRight = Math.Min(maxX - CutLeft, CutRight);
            CutBottom = Math.Max(0, Math.Min(maxY, CutBottom));
            CutTop = Math.Max(0, Math.Min(maxY - CutBottom, CutTop));
            CutBottom = Math.Min(maxY - CutTop, CutBottom);
        }
    }

    public class Confirm : Form
    {
        int secondsLeft = 20;
        readonly Label label;
        readonly Timer timer = new Timer();
        readonly Rectangle targetBounds;

        public Confirm() : this(Rectangle.Empty, null) { }

        public Confirm(Rectangle targetBounds, string displayName)
        {
            this.targetBounds = targetBounds;
            float k;
            using (var g = CreateGraphics()) k = g.DpiX / 96f;
            Text = string.IsNullOrEmpty(displayName) ? L.Caption : (L.Caption + " — " + displayName);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = targetBounds.IsEmpty ? FormStartPosition.CenterScreen : FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 11f);
            ClientSize = new Size((int)(480 * k), (int)(150 * k));
            label = new Label { Left = (int)(16 * k), Top = (int)(12 * k), Width = (int)(448 * k), Height = (int)(76 * k) };
            var keep = new Button { Text = L.T("Оставить", "Keep"), Left = (int)(16 * k), Top = (int)(96 * k), Width = (int)(216 * k), Height = (int)(40 * k) };
            var back = new Button { Text = L.T("Вернуть как было", "Revert"), Left = (int)(248 * k), Top = (int)(96 * k), Width = (int)(216 * k), Height = (int)(40 * k) };
            keep.Click += delegate { DialogResult = DialogResult.Yes; };
            back.Click += delegate { DialogResult = DialogResult.No; };
            CancelButton = back;
            Controls.AddRange(new Control[] { label, keep, back });
            ActiveControl = back; // a held Enter from the calibration screen must not keep the change
            timer.Interval = 1000;
            timer.Tick += delegate
            {
                if (--secondsLeft <= 0) DialogResult = DialogResult.No;
                else UpdateText();
            };
            UpdateText();
            timer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!targetBounds.IsEmpty)
            {
                int x = targetBounds.Left + (targetBounds.Width - Width) / 2;
                int y = targetBounds.Top + (targetBounds.Height - Height) / 2;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, Width, Height, Native.SWP_SHOWWINDOW);
            }
            Activate();
        }

        void UpdateText()
        {
            label.Text = L.T(
                "Картинку видно целиком?\nЕсли ничего не нажать, через " + secondsLeft + " с всё вернётся как было.",
                "Can you see the whole picture?\nIf you press nothing, everything reverts in " + secondsLeft + " s.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    public static class Program
    {
        static readonly string SettingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenShift", "settings.txt");
        static string Caption { get { return L.Caption; } }

        [STAThread]
        public static int Main(string[] args)
        {
            try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { Native.SetProcessDPIAware(); }
            Application.EnableVisualStyles();

            string command = "";
            string displayArg = null;
            foreach (string arg in args)
            {
                string a = arg.ToLowerInvariant();
                if (a.StartsWith("--lang=")) L.Russian = a.Substring("--lang=".Length) == "ru";
                else if (a.StartsWith("--display=")) displayArg = arg.Substring("--display=".Length);
                else if (command.Length == 0) command = a;
            }
            try { return Run(command, displayArg); }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        static int Run(string command, string displayArg)
        {
            DisplayConfig original = DisplayConfig.Query();
            var savedMap = SettingsStore.Load(SettingsFile);
            int explicitIndex = -1;
            if (!string.IsNullOrEmpty(displayArg))
            {
                explicitIndex = original.FindDisplay(displayArg);
                if (explicitIndex < 0)
                    throw new Exception(L.T(
                        "Экран «" + displayArg + "» не найден (активных экранов: " + original.Displays.Length + ").",
                        "Display \"" + displayArg + "\" was not found (active displays: " + original.Displays.Length + ")."));
            }

            if (command == "--reset")
            {
                if (explicitIndex >= 0) ResetDisplay(original, explicitIndex);
                else ResetAll(original);
                return 0;
            }
            if (command == "--apply")
            {
                return ApplySaved(original, savedMap, explicitIndex);
            }

            int count = original.Displays.Length;
            var drafts = new ShiftSettings[count];
            for (int i = 0; i < count; i++)
                SettingsStore.TryGetForDisplay(savedMap, original.Displays[i], count, out drafts[i]);

            int selected = explicitIndex >= 0 ? explicitIndex : original.DisplayAtPoint(Cursor.Position);
            bool tempUnshifted = false;
            DisplayConfig viewConfig = original;
            DialogResult result = DialogResult.Cancel;

            while (true)
            {
                // Calibrate on the unshifted picture so overlay pixels are panel pixels.
                if (!original.Displays[selected].IsIdentity)
                {
                    viewConfig = original.WithIdentity(selected);
                    DisplayConfig.Check(viewConfig.Apply(DisplayConfig.SDC_APPLY),
                        L.T("Не удалось временно убрать сдвиг", "Could not temporarily remove the shift"));
                    tempUnshifted = true;
                }
                else if (tempUnshifted)
                {
                    Restore(original);
                    viewConfig = original;
                    tempUnshifted = false;
                }
                else
                {
                    viewConfig = original;
                }

                DisplayInfo d = viewConfig.Displays[selected];
                ShiftSettings cur = drafts[selected];
                string header = count > 1
                    ? string.Format(
                        L.T("Экран {0} из {1}: {2}   (Space или 1–{3} — переключить)",
                            "Display {0} of {1}: {2}   (Space or 1–{3} to switch)"),
                        selected + 1, count, d.Label, Math.Min(9, count))
                    : null;

                int switchTarget = -1;
                using (var overlay = new Overlay(d.PanelBounds, d.GdiName, header, selected, count,
                    cur.CutLeft, cur.CutTop, cur.CutRight, cur.CutBottom, cur.Crisp))
                {
                    result = overlay.ShowDialog();
                    drafts[selected] = new ShiftSettings(
                        overlay.CutLeft, overlay.CutTop, overlay.CutRight, overlay.CutBottom, overlay.Crisp);
                    switchTarget = overlay.SwitchTarget;
                }

                if (result == DialogResult.Ignore && switchTarget >= 0 && switchTarget < count)
                {
                    selected = switchTarget;
                    continue;
                }
                break;
            }

            DisplayInfo target = original.Displays[selected];
            ShiftSettings chosen = drafts[selected];

            if (result == DialogResult.Retry)
            {
                ResetDisplay(original, selected);
                MessageBox.Show(L.T("Сдвиг убран, картинка снова на весь экран.", "The shift is removed, the picture is full screen again."), Caption);
                return 0;
            }
            if (result != DialogResult.OK)
            {
                if (tempUnshifted) Restore(original);
                return 0;
            }

            Size newDesktop;
            Rectangle newRegion;
            if (!Planner.Plan(target.Panel, target.GdiName, chosen.CutLeft, chosen.CutTop, chosen.CutRight, chosen.CutBottom, chosen.Crisp, out newDesktop, out newRegion))
            {
                if (tempUnshifted) Restore(original);
                MessageBox.Show(L.T(
                    "В режиме «чётко» картинка не помещается. Выберите Tab режим «вся картинка».",
                    "The picture does not fit in crisp mode. Press Tab to switch to fill mode."), Caption);
                return 1;
            }

            DisplayConfig next = original.With(selected, newDesktop, newRegion);
            int rc = next.Apply(DisplayConfig.SDC_VALIDATE);
            if (rc == 0) rc = next.Apply(DisplayConfig.SDC_APPLY);
            if (rc != 0)
            {
                if (tempUnshifted) Restore(original);
                MessageBox.Show(L.T(
                    "Windows не приняла такой режим (код " + rc + "). Ничего не изменено.",
                    "Windows rejected this mode (code " + rc + "). Nothing was changed."), Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }

            DialogResult answer;
            DisplayInfo appliedDisplay = next.Displays[selected];
            using (var confirm = new Confirm(appliedDisplay.DesktopBounds, count > 1 ? appliedDisplay.Name : null))
                answer = confirm.ShowDialog();
            if (answer == DialogResult.Yes)
            {
                DisplayConfig.Check(next.Apply(DisplayConfig.SDC_APPLY | DisplayConfig.SDC_SAVE_TO_DATABASE),
                    L.T("Не удалось сохранить сдвиг", "Could not save the shift"));
                SettingsStore.SaveDisplay(SettingsFile, target.Id, chosen, original.Displays);
            }
            else
            {
                Restore(original);
            }
            return 0;
        }

        static int ApplySaved(DisplayConfig current, Dictionary<string, ShiftSettings> savedMap, int explicitIndex)
        {
            if (savedMap.Count == 0) return 0;
            int count = current.Displays.Length;
            int start = explicitIndex >= 0 ? explicitIndex : 0;
            int end = explicitIndex >= 0 ? explicitIndex : count - 1;

            DisplayConfig next = current;
            bool changed = false;
            for (int i = start; i <= end; i++)
            {
                DisplayInfo d = next.Displays[i];
                ShiftSettings s;
                if (!SettingsStore.TryGetForDisplay(savedMap, d, count, out s)) continue;
                Size desktop;
                Rectangle region;
                if (!Planner.Plan(d.Panel, d.GdiName, s.CutLeft, s.CutTop, s.CutRight, s.CutBottom, s.Crisp, out desktop, out region))
                    return 1;
                if (d.Desktop == desktop && d.Region == region) continue;
                next = next.With(i, desktop, region);
                changed = true;
            }
            if (!changed) return 0;
            DisplayConfig.Check(next.Apply(DisplayConfig.SDC_APPLY | DisplayConfig.SDC_SAVE_TO_DATABASE),
                L.T("Не удалось применить сдвиг", "Could not apply the shift"));
            return 0;
        }

        static void Restore(DisplayConfig original)
        {
            if (original.Apply(DisplayConfig.SDC_APPLY) != 0) DisplayConfig.ApplyDatabase();
        }

        static void ResetDisplay(DisplayConfig current, int index)
        {
            DisplayConfig.Check(current.WithIdentity(index).Apply(DisplayConfig.SDC_APPLY | DisplayConfig.SDC_SAVE_TO_DATABASE),
                L.T("Не удалось убрать сдвиг", "Could not remove the shift"));
            SettingsStore.RemoveDisplay(SettingsFile, current.Displays[index].Id, current.Displays);
        }

        static void ResetAll(DisplayConfig current)
        {
            DisplayConfig.Check(current.WithAllIdentity().Apply(DisplayConfig.SDC_APPLY | DisplayConfig.SDC_SAVE_TO_DATABASE),
                L.T("Не удалось убрать сдвиг", "Could not remove the shift"));
            if (File.Exists(SettingsFile)) File.Delete(SettingsFile);
        }
    }
}
