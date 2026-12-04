using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using fast.utils;
using Microsoft.WindowsAPICodePack.Shell;
using Microsoft.WindowsAPICodePack.Shell.PropertySystem;
using ServiceStack;

namespace fast
{
    public partial class SoundPlayer : Form
    {
      private Runner.Handler callback = null;
      public AxWMPLib.AxWindowsMediaPlayer axWindowsMediaPlayer1;
        public SoundPlayer(string path, Runner.Handler callback)
        {

            if (callback!=null)
            {
              this.callback = callback;
            }
            InitializeComponent();
            axWindowsMediaPlayer1.URL = path;
            axWindowsMediaPlayer1.settings.volume = 100;
            axWindowsMediaPlayer1.PlayStateChange += AxWindowsMediaPlayer1_StatusChange;
            axWindowsMediaPlayer1.Ctlcontrols.stop();
            Load += MLoad;
    }
        public SoundPlayer(string path)
        {
            InitializeComponent();
            axWindowsMediaPlayer1.URL = path;
            axWindowsMediaPlayer1.settings.volume = 100;
            axWindowsMediaPlayer1.Ctlcontrols.stop();
            Load += MLoad;
        }

        private void AxWindowsMediaPlayer1_StatusChange(object sender, AxWMPLib._WMPOCXEvents_PlayStateChangeEvent e)
        {
          if (e.newState==8 && callback != null)
          {
            callback();
          }
        }

    private void MLoad(object sender, EventArgs e)
        {
            Hide();
            axWindowsMediaPlayer1.Width = 0;
            axWindowsMediaPlayer1.Height = 0;
        }

        public void Play()
        {
            axWindowsMediaPlayer1.Ctlcontrols.play();
        }

        ///　<summary>
        ///　获取媒体文件属性信息
        ///　</summary>
        ///　<param name="path">媒体文件具体路径</param>
        ///　<param name="icolumn">具体属性的顺序值（-1简介信息 1文件大小 21时长 22比特率）</param>
        ///　<returns></returns> 
        public static int[] GetFrameSize(string path)
        {
            try
            {
                ShellFile shellFile = ShellFile.FromFilePath(path);
                var height = shellFile.Properties.System.Video.FrameHeight.Value;
                var width = shellFile.Properties.System.Video.FrameWidth.Value;
                shellFile.Dispose();
                return new int[] { (int)width, (int)height };
            }
            catch (Exception)
            {
                return new int[] { 0, 0 };
            }
        }

    private void SoundPlayer_Load(object sender, EventArgs e) {

    }
  }
}
