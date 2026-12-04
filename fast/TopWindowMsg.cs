using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using WindowApi = fast.utils.WindowApi;

namespace fast
{
    public class TopWindowMsg
    {
        /// <summary>
        /// 句柄
        /// </summary>
        public IntPtr Hwnd { get; }


        public TopWindowMsg(IntPtr hwnd)
        {
            Hwnd = hwnd;
        }
        public TopWindowMsg()
        {
            Hwnd = GetForegroundWindow();
        }

        private string title;
        public string GetTitle()
        {
            if (title != null)
            {
                return title;
            }
            var windowTitle = new StringBuilder(256);
            GetWindowText(Hwnd, windowTitle, windowTitle.Capacity);
            title = windowTitle.ToString();
            return title;
        }

        private string className;
        public string GetClassName()
        {
            if (className != null)
            {
                return className;
            }
            var classNameSb = new StringBuilder(256);
            GetClassName(Hwnd, classNameSb, classNameSb.Capacity);
            className = classNameSb.ToString();
            return className;
        }

        private Process process;
        public Process GetProcess()
        {
            if (process != null)
            {
                return process;
            }

            try
            {
              process = WindowApi.GetProcess(Hwnd);
              return process;
            }
            catch (Exception)
            {
            }
            return new Process();
        }

        /// <summary>
        /// 是否为当前程序的窗口
        /// </summary>
        /// <returns></returns>
        public bool IsOwnWindow()
        {
            var processName = WindowApi.GetProcessName(Hwnd);
            return processName == App.ProcessName || processName == "fast.vshost";
        }


        public IntPtr GetParentWindow()
        {
            return GetParent(Hwnd);
        }




        #region 引用window api

        /// <summary>
        /// 该函数获得一个指定子窗口的父窗口句柄。
        /// </summary>
        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Auto)]
        public static extern IntPtr GetParent(IntPtr hWnd);

        //获取当前激活窗口
        [DllImport("user32.dll", CharSet = CharSet.Auto, ExactSpelling = true)]
        public static extern IntPtr GetForegroundWindow();

        //获取窗口标题
        [DllImport("user32", SetLastError = true)]
        public static extern int GetWindowText(
        IntPtr hWnd, //窗口句柄
        StringBuilder lpString, //标题
        int nMaxCount  //最大值
        );

        //获取类的名字
        [DllImport("user32.dll")]
        private static extern int GetClassName(
            IntPtr hWnd, //句柄
            StringBuilder lpString, //类名
            int nMaxCount //最大值
        );

        #endregion


    }
}
