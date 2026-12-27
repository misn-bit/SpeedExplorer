using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpeedExplorer
{
    // Thin wrapper around ListView used to keep the dark background stable.
    // We intentionally rely on native marquee selection (rubber-band box).
    //
    // Caution: the hover handling in WndProc is a hard-won fix for the
    // ListView hover flicker and the scroll hover leftover. The _paintDepth
    // guard, CDRF_SKIPDEFAULT on CDDS_ITEMPREPAINT, and the WM_SETREDRAW
    // hold for wheel scrolls work together; earlier attempts that painted
    // outside a real repaint, or let comctl32 draw its hot-item overlay
    // over our rows, brought the flicker back. If a change here seems
    // needed, please check with the user first and explain what is wrong
    // and why the change is safe, rather than editing it directly.
    public class PolishedListView : ListView
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_SETREDRAW = 0x000B;
        private const int WM_PRINTCLIENT = 0x0318;
        private const int WM_VSCROLL = 0x0115;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int LVM_GETHEADER = 0x101F;
        // Live search result updates must preserve the user's viewport.
        private const int LVM_SETITEMCOUNT = 0x102F;
        private const int LVSICF_NOSCROLL = 0x0002;
        private const int WM_REFLECT_NOTIFY = 0x204E; // WM_REFLECT + WM_NOTIFY
        private const int NM_CUSTOMDRAW = -12;
        private const int CDDS_ITEMPREPAINT = 0x00010001;
        private const int CDRF_SKIPDEFAULT = 0x00000004;
        // MK_LBUTTON | MK_RBUTTON | MK_CONTROL | MK_MBUTTON
        private const int MK_BUTTONS_OR_CONTROL = 0x0001 | 0x0002 | 0x0008 | 0x0010;
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_UPDATENOW = 0x0100;
        private const uint RDW_FRAME = 0x0400;

        public event EventHandler? ScrollActivity;

        // Raised as a Details-view repaint is about to start. Rows invalidated
        // by a handler are still included in that repaint.
        public event EventHandler? BeforePaint;

        // Above zero only while the control is really repainting.
        private int _paintDepth;

        [StructLayout(LayoutKind.Sequential)]
        private struct NMHDR
        {
            public IntPtr hwndFrom;
            public IntPtr idFrom;
            public int code;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SCROLLINFO
        {
            public int cbSize;
            public uint fMask;
            public int nMin;
            public int nMax;
            public int nPage;
            public int nPos;
            public int nTrackPos;
        }

        private const int SIF_RANGE = 0x001;
        private const int SIF_PAGE = 0x002;
        private const int SIF_POS = 0x004;
        private const int SB_VERT = 1;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetScrollInfo(IntPtr hWnd, int nBar, ref SCROLLINFO lpScrollInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        public PolishedListView()
        {
            // Keeps LVS_EX_DOUBLEBUFFER set. Without this, WinForms clears that
            // style whenever it re-applies the extended styles itself.
            DoubleBuffered = true;
        }

        protected override void OnLostFocus(EventArgs e)
        {
            try
            {
                base.OnLostFocus(e);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Guard against transient focus index issues when switching view modes.
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try
            {
                base.OnHandleDestroyed(e);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Guard against transient selection/index issues during view mode switches.
            }
        }

        protected override void WndProc(ref Message m)
        {
            // .NET 10's VirtualListSize setter sends LVM_SETITEMCOUNT without
            // flags. Without LVSICF_NOSCROLL, comctl32 can scroll to the
            // focused row before WinForms restores the saved top row, so live
            // search batches fight the user's wheel scrolling.
            // Do not remove or bypass this guard, and keep it before
            // base.WndProc; moving it afterward is too late and reintroduces
            // the search scrolling jump. Count 0 is deliberately left alone
            // so explicit list resets still return to the top.
            if (m.Msg == LVM_SETITEMCOUNT && m.WParam != IntPtr.Zero)
                m.LParam = (IntPtr)(m.LParam.ToInt64() | LVSICF_NOSCROLL);

            // Caution: this method is the core of the hover flicker fix.
            // Keep the order and the _paintDepth guard as they are: the
            // BeforePaint hook must run before _paintDepth is raised, and
            // non-paint custom-draw notifications must be answered with
            // CDRF_DODEFAULT so DrawItem never paints on the live screen.
            // If a change here seems needed, please check with the user
            // first and explain what is wrong and why the change is safe,
            // rather than editing it directly.
            // comctl32 also sends custom draw notifications outside painting,
            // e.g. on mouse move, to find out which font an item uses. WinForms
            // raises DrawItem for those too, with a DC for the live screen: the
            // row gets cleared and redrawn in view of the user, bypassing double
            // buffering. That is the hover flicker. Answer "default" instead.
            if (m.Msg == WM_REFLECT_NOTIFY && OwnerDraw && _paintDepth == 0 && IsCustomDraw(m.LParam))
            {
                m.Result = IntPtr.Zero; // CDRF_DODEFAULT
                return;
            }

            // Must stay above the _paintDepth increment: anything the handler
            // triggers is not painting and must not draw.
            if (m.Msg == WM_PAINT && View == View.Details)
                BeforePaint?.Invoke(this, EventArgs.Empty);

            bool painting = m.Msg == WM_PAINT || m.Msg == WM_PRINTCLIENT;
            // A native scroll moves the old pixels on screen first and redraws
            // after, so a screen refresh in between shows the highlight on the old
            // row. For a plain wheel scroll, hold screen output, then paint the
            // result in one go. DefWindowProc is called directly so the ListView
            // itself isn't told drawing is off and scrolls as usual.
            bool wheelScroll = m.Msg == WM_MOUSEWHEEL && View == View.Details && Visible
                && (m.WParam.ToInt64() & MK_BUTTONS_OR_CONTROL) == 0;

            if (painting)
                _paintDepth++;
            if (wheelScroll)
                DefWindowProc(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            try
            {
                base.WndProc(ref m);
            }
            finally
            {
                if (painting)
                    _paintDepth--;
                if (wheelScroll && IsHandleCreated)
                {
                    DefWindowProc(Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
                    // RDW_FRAME: the scrollbar has to be redrawn too.
                    RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_FRAME | RDW_UPDATENOW);
                }
            }

            // base has just raised DrawItem. In Details view WinForms then asks
            // comctl32 for per-subitem notifications, and comctl32 paints its own
            // selection/hot overlay in between, covering the text. Override that
            // answer: DrawItem paints the whole row and nothing draws over it.
            if (m.Msg == WM_REFLECT_NOTIFY && OwnerDraw && View == View.Details && IsItemPrePaint(m.LParam))
                m.Result = (IntPtr)CDRF_SKIPDEFAULT;

            if (m.Msg == WM_VSCROLL || m.Msg == WM_MOUSEWHEEL)
                ScrollActivity?.Invoke(this, EventArgs.Empty);
            if (m.Msg == WM_PAINT)
                PaintTailBackgroundSafe();
        }

        private static bool IsCustomDraw(IntPtr lParam)
            => Marshal.PtrToStructure<NMHDR>(lParam).code == NM_CUSTOMDRAW;

        private static bool IsItemPrePaint(IntPtr lParam)
        {
            if (!IsCustomDraw(lParam))
                return false;
            // NMCUSTOMDRAW.dwDrawStage directly follows the header.
            return Marshal.ReadInt32(lParam, Marshal.SizeOf<NMHDR>()) == CDDS_ITEMPREPAINT;
        }

        private void PaintTailBackgroundSafe()
        {
            if (IsDisposed || !IsHandleCreated || View != View.Details)
                return;
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return;
            if ((Control.MouseButtons & MouseButtons.Left) == MouseButtons.Left && Capture)
                return;

            try
            {
                // The empty strip below the last row can only be visible when the
                // list is scrolled to its bottom. Measuring the last item's rect
                // (GetItemRect) is expensive for huge virtual lists — it forces
                // layout of every row in between — and it used to run on every
                // WM_PAINT. Skip the whole tail paint unless the bottom is on screen.
                if (!BottomOfListIsOnScreen())
                    return;

                int headerHeight = GetHeaderHeight();
                int tailTop = headerHeight;

                int count = VirtualMode ? VirtualListSize : Items.Count;
                if (count > 0)
                {
                    // This paint runs after the native ListView has finished
                    // drawing. If the virtual row bounds are unavailable, do
                    // not guess from the header: that could paint over rows.
                    Rectangle lastRect;
                    try { lastRect = GetItemRect(count - 1, ItemBoundsPortion.Entire); }
                    catch { return; }

                    if (lastRect.Height <= 0 || lastRect.Bottom <= headerHeight)
                        return;

                    tailTop = Math.Max(headerHeight, lastRect.Bottom);
                }

                if (tailTop < 0 || tailTop >= ClientSize.Height)
                    return;

                using var g = Graphics.FromHwnd(Handle);
                using var b = new SolidBrush(BackColor);
                g.FillRectangle(b, 0, tailTop, ClientSize.Width, ClientSize.Height - tailTop);
            }
            catch
            {
                // Best-effort visual cleanup.
            }
        }

        private bool BottomOfListIsOnScreen()
        {
            var si = new SCROLLINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<SCROLLINFO>(),
                fMask = SIF_RANGE | SIF_PAGE | SIF_POS
            };
            if (!GetScrollInfo(Handle, SB_VERT, ref si) || si.nMax <= 0)
                return true; // Can't tell — keep the previous (safe) behavior.

            // Standard Win32 scrollbar math: the end of the content is on screen
            // only when the page covers the end of the range.
            return si.nPos + si.nPage > si.nMax;
        }

        private int GetHeaderHeight()
        {
            try
            {
                var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
                if (header == IntPtr.Zero)
                    return 0;
                if (!GetWindowRect(header, out var rc))
                    return 0;

                var topLeft = PointToClient(new Point(rc.Left, rc.Top));
                var bottomRight = PointToClient(new Point(rc.Right, rc.Bottom));
                return Math.Max(0, bottomRight.Y - topLeft.Y);
            }
            catch
            {
                return 0;
            }
        }

    }
}
