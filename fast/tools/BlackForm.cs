using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using blackForm;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools
{
    public partial class BlackForm : Form
    {



        private double maxBlue = 210.0;
        //private double maxBlue = 150.0;






        private const uint WS_EX_LAYERED = 0x80000;

        private const int WS_EX_TRANSPARENT = 0x20;

        private const int GWL_STYLE = (-16);

        private const int GWL_EXSTYLE = (-20);

        private const int LWA_ALPHA = 0x2;

        [DllImport("user32", EntryPoint = "SetWindowLong")]

        private static extern uint SetWindowLong(

        IntPtr hwnd,

        int nIndex,

        uint dwNewLong

        );


        /// <summary>
        /// 使窗口有鼠标穿透功能
        /// </summary>
        public void CanPenetrate()
        {
            //uint intExTemp = GetWindowLong(this.Handle, GWL_EXSTYLE);

            uint oldGWLEx = SetWindowLong(this.Handle, GWL_EXSTYLE, WS_EX_TRANSPARENT | WS_EX_LAYERED);

            //SetLayeredWindowAttributes(this.Handle, 0, 100, LWA_ALPHA);
        }
        private static readonly Random rand = new Random();


        private int alpha = 0;
        int maxWidth = Screen.PrimaryScreen.Bounds.Width;
        int maxHeight = Screen.PrimaryScreen.Bounds.Height;
        int mWidth = 1;
        int mHeight = 1;
        private int mTop;
        private int mLeft;


        Image screenImage;



        public BlackForm()
        {
            InitializeComponent();
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer, true);
            TaskThread.topHwndChanged += TopHanderChanged;
        }

        void TopHanderChanged(object sender, EventArgs eventArgs)
        {
            isTopHwndChange = true;
        }

        Dictionary<int, Image> bitmaps = new Dictionary<int, Image>();
        public void SetSize(int width, int height)
        {
            mWidth = width < 1 ? 1 : width;
            mHeight = height < 1 ? 1 : height;
            mWidth = mWidth > maxWidth ? maxWidth : mWidth;
            mHeight = mHeight > maxHeight ? maxHeight : mHeight;

            var key = 10000 * width + height;
            if (bitmaps.ContainsKey(key))
            {
                screenImage = bitmaps[key];
            }
            else
            {
                screenImage = new Bitmap(mWidth, mHeight);
                bitmaps[key] = screenImage;
            }
        }



        private void BlackForm_Load(object sender, EventArgs e)
        {
            CanPenetrate();
            screenImage = new Bitmap(mWidth, mHeight);
        }

        private void SetBackground(Image img)
        {
            try
            {
                var bitmap = (Bitmap)img;
                if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
                {
                    throw new ApplicationException();
                }
                var hObject = IntPtr.Zero;
                var zero = IntPtr.Zero;
                var hDC = Win32.GetDC(IntPtr.Zero);
                var ptr2 = Win32.CreateCompatibleDC(hDC);
                try
                {
                    hObject = bitmap.GetHbitmap(Color.FromArgb(0));
                    zero = Win32.SelectObject(ptr2, hObject);
                    var size2 = new Win32.Size(bitmap.Width, bitmap.Height);
                    var psize = size2;
                    var point3 = new Win32.Point(0, 0);
                    var pprSrc = point3;
                    point3 = new Win32.Point(mLeft, mTop);
                    var pptDst = point3;
                    var pblend = new Win32.BLENDFUNCTION
                    {
                        BlendOp = 0,
                        BlendFlags = 0,
                        SourceConstantAlpha = 0xff,
                        AlphaFormat = 1
                    };
                    Win32.UpdateLayeredWindow(this.Handle, hDC, ref pptDst, ref psize, ptr2, ref pprSrc, 0, ref pblend, 2);
                }
                catch (Exception exception1)
                {
                    var exception = exception1;
                    throw exception;
                }
                finally
                {
                    Win32.ReleaseDC(IntPtr.Zero, hDC);
                    if (hObject != IntPtr.Zero)
                    {
                        Win32.SelectObject(ptr2, zero);
                        Win32.DeleteObject(hObject);
                    }
                    Win32.DeleteDC(ptr2);
                }
            }
            catch (Exception e)
            {
                MessageBox.Show(e.Message);
            }
        }


        protected override CreateParams CreateParams
        {
            get
            {
                var createParams = base.CreateParams;
                createParams.ExStyle |= 0x80000;
                return createParams;
            }
        }


        #region 取坐标点颜色
        [DllImport("gdi32")]
        private static extern int GetPixel(int hdc, int nXPos, int nYPos);
        [DllImport("user32")]
        private static extern int GetWindowDC(int hwnd);
        [DllImport("user32")]
        private static extern int ReleaseDC(int hWnd, int hDC);

        private byte GetBlueColor(int x, int y)
        {
            var lDC = GetWindowDC(0);
            var intColor = GetPixel(lDC, x, y);
            ReleaseDC(0, lDC);
            return (byte)((intColor >> 0x10) & 0xffL);
        }
        #endregion



        public delegate void UIHander();

        private UIHander hander;
        public void Refesh()
        {
            if (hander == null)
            {

            }
            hander = new UIHander(() =>
            {
                RefeshUI();
            });
            Invoke(hander);
        }



        private bool isShowLast;
        private WindowApi.RECT lastBlackRect;
        private WindowApi.RECT lastTopRect;
        private WindowApi.RECT topRect;
        private WindowApi.RECT rectNew = new WindowApi.RECT();
        //private int averageOld;
        private int average;
        private static short pointNum = 20;

        //private IntPtr lastTopHwnd;
        private IntPtr topHwnd;


        int screenWidth = Screen.PrimaryScreen.Bounds.Width;
        int screenHeight = Screen.PrimaryScreen.Bounds.Height;


        bool isEnlarge;
        private bool isLastEnlarge;
        private short mTime;
        private bool isTopHwndChange;
        private bool isRefrshFixWindow;
        private void RefeshUI()
        {
            //显示主窗口  就不刷新遮罩
            if (App.mainWindow.IsVisible)
            {
                return;
            }

            var currentWindow = new TopWindowMsg();
            if (currentWindow.IsOwnWindow())
            {
                return;
            }

            isTopHwndChange |= topHwnd != currentWindow.Hwnd;
            topHwnd = currentWindow.Hwnd;

            topRect = rectNew;
            WindowApi.GetWindowRect(topHwnd, ref topRect);
            //            isTopHwndChange = topHwnd != lastTopHwnd;


            // 活动窗口没有发生变化 3s内不刷新遮罩
            if (!isTopHwndChange)
            {

                //lastTopHwnd = topHwnd;

                var isTopRectNoChange = topRect.Top == lastTopRect.Top
                                   && topRect.Left == lastTopRect.Left
                                   && topRect.Right == lastTopRect.Right
                                   && topRect.Bottom == lastTopRect.Bottom;
                lastTopRect = topRect;
                if (isTopRectNoChange)
                {
                    if (mTime++ < 30)
                    {

                        //同一窗口 亮度变化时  透明度渐变过渡
                        if (isRefrshFixWindow)
                        {
                            if (fixWindowAlphaChange > 0) //增加不透明度的情况
                            {
                                if (alpha > lastFixWindowAlpha + fixWindowAlphaChange)
                                {
                                    SetAlpha(lastFixWindowAlpha + fixWindowAlphaChange);
                                }
                            }
                            else if (fixWindowAlphaChange < 0)//减少情况
                            {
                                if (alpha < lastFixWindowAlpha + fixWindowAlphaChange)
                                {
                                    SetAlpha(lastFixWindowAlpha + fixWindowAlphaChange);
                                }
                            }

                        }
                        return;
                    }
                    mTime = 0;
                    isRefrshFixWindow = true;
                }
                else
                {
                    isRefrshFixWindow = false;
                }


            }
            else
            {
                isRefrshFixWindow = false;
            }




            mLeft = topRect.Left;
            mTop = topRect.Top;

            var nWidth = topRect.Right - topRect.Left;
            var nHeight = topRect.Bottom - topRect.Top;

            var isOnlyMoveBlack = !isLastEnlarge && !isTopHwndChange;


            //新窗口覆盖上一次遮罩
            var isOver = topRect.Left <= lastBlackRect.Left
                && topRect.Top <= lastBlackRect.Top
                && topRect.Right >= lastBlackRect.Right
                && topRect.Bottom >= lastBlackRect.Bottom;

            var isFullScreen = topRect.Left <= 0
                && topRect.Top <= 0
                && topRect.Right >= screenWidth - 5
                && topRect.Bottom >= screenHeight - 5;

            /*
             * 1.刷新遮罩:
             *       新窗口覆盖上一次的遮罩
             *       上一次没有遮罩
             *       
             * 2.上一次有遮罩:
             *       扩大遮罩面积: 新窗口也需要遮罩
             *       继续上一次的遮罩: 新窗口不需要遮罩
             */

            // 遮罩扩大
            if (!isOnlyMoveBlack && isShowLast)
            {

                if (!isOver && !isFullScreen)
                {
                    var isTopInBlack = topRect.Left > lastBlackRect.Left
                                  && topRect.Top > lastBlackRect.Top
                                  && topRect.Right < lastBlackRect.Right
                                  && topRect.Bottom < lastBlackRect.Bottom;
                    if (isTopInBlack)
                    {
                        return;
                    }


                    if (IsLighter(nWidth, nHeight))
                    {
                        //扩大遮罩范围
                        if (topRect.Left > lastBlackRect.Left)
                        {
                            topRect.Left = lastBlackRect.Left;
                        }


                        if (topRect.Top > lastBlackRect.Top)
                        {
                            topRect.Top = lastBlackRect.Top;
                        }

                        if (topRect.Right < lastBlackRect.Right)
                        {
                            topRect.Right = lastBlackRect.Right;
                        }

                        if (topRect.Bottom < lastBlackRect.Bottom)
                        {
                            topRect.Bottom = lastBlackRect.Bottom;
                        }
                        mLeft = topRect.Left;
                        mTop = topRect.Top;
                        nWidth = topRect.Right - topRect.Left;
                        nHeight = topRect.Bottom - topRect.Top;
                        isEnlarge = true;

                        ShowForm(nWidth, nHeight);
                    }
                    else
                    {
                        isTopHwndChange = false;
                        return; //不改变上一次的遮罩
                    }
                }
            }

            isTopHwndChange = false;



            //刷新遮罩
            if (IsLighter(nWidth, nHeight))
            {  //已经显示遮罩  只有新窗口覆盖遮罩  才刷新遮罩
                if (!isShowLast || isOnlyMoveBlack || (isShowLast && isOver))
                {
                    isEnlarge = false;
                    isLastEnlarge = false;
                    ShowForm(nWidth, nHeight);
                }
            }
            else
            {
                //新窗口覆盖上一次遮罩(或者全屏)  才隐藏
                if (isShowLast && average < maxBlue - 10 && (isOver || isFullScreen))
                {
                    if (isRefrshFixWindow)
                    {
                        alpha = 0;
                        fixWindowAlphaChange = (alpha - lastFixWindowAlpha) / 20;
                    }
                    else
                    {
                        HideForm();
                    }
                }
            }


        }

        private void HideForm()
        {
            isEnlarge = false;
            isLastEnlarge = false;
            var g = Graphics.FromImage(screenImage);
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.SmoothingMode = SmoothingMode.HighSpeed;
            SetBackground(screenImage);
            isShowLast = false;
            lastBlackRect = rectNew;
            lastAlpha = 0;


        }


        private int lastAlpha = 0;
        private int lastFixWindowAlpha = 0;
        private int fixWindowAlphaChange = 0;
        private void ShowForm(int nWidth, int nHeight)
        {
            //蓝光超过150 调整透明度 透射后150

            SetSize(nWidth, nHeight);
            alpha = (int)((1 - maxBlue / average) * 255);
            var isRectChanged = topRect.Left != lastBlackRect.Left
                    && topRect.Top != lastBlackRect.Top
                    && topRect.Right != lastBlackRect.Right
                    && topRect.Bottom != lastBlackRect.Bottom;
            lastBlackRect = topRect;



            /*
             * 防止遮罩来回调整亮度
             * 
             * 不用调节:
             *     接近maxBlue
             *     比较微弱的不透明
             *     遮罩范围没有变化  变亮不响应
             *     
             */
            var isNoChange = Math.Abs(average - maxBlue) < 20
                             || alpha < 10
                             || (alpha < lastAlpha && !isRectChanged)
                ;

            if (isNoChange && !isEnlarge)
            {
                return;
            }

            //遮罩扩大 屏幕只允许变暗  避免明暗来回闪屏
            if (isEnlarge && alpha < lastAlpha)
            {
                alpha = lastAlpha;
            }
            else
            {
                lastAlpha = alpha;
            }




            //设置遮罩透明度
            if (!isRefrshFixWindow)
            {
                SetAlpha(alpha);
            }
            else
            {
                fixWindowAlphaChange = (alpha - lastFixWindowAlpha) / 20;
            }

            isShowLast = true;
            if (this.Handle == TopWindowMsg.GetForegroundWindow())
            {
                WindowApi.SetForeground(topHwnd);
            }

            if (isEnlarge)
            {
                isLastEnlarge = true;
            }

            GC.Collect();
        }

        private void SetAlpha(int nAlpha)
        {
            var g = Graphics.FromImage(screenImage);
            g.Clear(Color.FromArgb(nAlpha, 0, 0, 0));
            g.SmoothingMode = SmoothingMode.HighSpeed;
            SetBackground(screenImage);
            lastFixWindowAlpha = nAlpha;
            lastAlpha = nAlpha;

        }

        private short[] pointBlues = new short[pointNum];
        private bool IsLighter(int nWidth, int nHeight)
        {
            //            var n = pointNum > nWidth ? nWidth : pointNum;
            //            n = n > nHeight ? nHeight : n;
            //            var sum = 0;
            //            if (n == 0)
            //            {
            //                return false;
            //            }
            //            var w = nWidth / n;
            //            var h = nHeight / n;
            //
            //            for (var i = 0; i < n; i++)
            //            {
            //                sum += GetBlueColor(mLeft + w * i + 2, mTop + h * i + 2);
            //            }


            for (int i = 0; i < pointNum; i++)
            {
                pointBlues[i] = GetBlueColor(
                    mLeft + mWidth * (i + 1) / (pointNum + 1),
                    mTop + mHeight * (i + 1) / (pointNum + 1)
                    );

            }


            //去掉3个最大值 3个最小值
            Array.Sort(pointBlues);
            var sum = 0;
            for (int i = 3; i < pointNum - 3; i++)
            {
                sum += pointBlues[i];
            }
            average = sum / (pointNum - 6);
            //            if (average == averageOld)
            //            {
            //                return false;
            //            }
            //            averageOld = average;
            return average > maxBlue;

        }

        private void timer_Tick(object sender, EventArgs e)
        {
            RefeshUI();
        }
    }
}
