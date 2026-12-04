using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using fast;
using fast.utils;
using Cursor = System.Windows.Forms.Cursor;
using KeyEventArgs = System.Windows.Forms.KeyEventArgs;
using Mouse = fast.utils.Mouse;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  public partial class GetColorForm : Form {
    public GetColorForm() {
      InitializeComponent();
      if (ThemeManager.Current == "light") {
        BackColor = Color.FromArgb(248, 247, 244);
        pictureBox1.BackColor = BackColor;
        lblRGB.ForeColor = Color.FromArgb(47, 125, 50);
      }
    }

    public GetColor GetColorWindow { get; set; }



    #region 定义快捷键
    //如果函数执行成功，返回值不为0。       
    //如果函数执行失败，返回值为0。要得到扩展错误信息，调用GetLastError。        
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(
    IntPtr hWnd,                //要定义热键的窗口的句柄            
    int id,                     //定义热键ID（不能与其它ID重复）                       
    KeyModifiers fsModifiers,   //标识热键是否在按Alt、Ctrl、Shift、Windows等键时才会生效         
    Keys vk                     //定义热键的内容            
);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(
        IntPtr hWnd,                //要取消热键的窗口的句柄            
        int id                      //要取消热键的ID            
    );
    //定义了辅助键的名称（将数字转变为字符以便于记忆，也可去除此枚举而直接使用数值）        
    [Flags()]
    public enum KeyModifiers {
      None = 0,
      Alt = 1,
      Ctrl = 2,
      Shift = 4,
      WindowsKey = 8
    }
    #endregion




    int screenWidth;        //屏幕宽度
    int screenHeight;       //屏幕高度
    int mx;                 //鼠标x坐标
    int my;                 //鼠标y坐标
    const int imgWidth = 234;//放大后图片的宽度
    const int imgHeight = 134;//放大后图片的高度

    private void Form1_Load(object sender, EventArgs e) {
      this.Location = new Point(-1000, -1000);
      screenWidth = Screen.PrimaryScreen.WorkingArea.Width;
      screenHeight = Screen.PrimaryScreen.WorkingArea.Height;
      this.TopMost = true;

    }

    private string rgb;
    private short distance = 28;
    private bool isChangedSizeOnce;
    private string colorText;
    private string colorText2;
    private string colorText3;
    private string point;
    private void timer1_Tick(object sender, EventArgs e) {

      RegisterHotKey(Handle, 81, KeyModifiers.None, Keys.Escape);
      mx = Control.MousePosition.X;
      my = Control.MousePosition.Y;
      Point pt = new Point(mx, my);
      
      Color cl = WindowApi.GetColor(pt);


      // 有一层透明度为01 的遮罩
      var t = 1.0 + 1.0 / 0xff;
      var r = (byte)Math.Round(cl.R * t, 0);
      var g = (byte)Math.Round(cl.G * t, 0);
      var b = (byte)Math.Round(cl.B * t, 0);


      var redString = Convert.ToString(r, 16);
      var greenString = Convert.ToString(g, 16);
      var blueString = Convert.ToString(b, 16);

      redString = redString.Length == 1 ? "0" + redString : redString;
      greenString = greenString.Length == 1 ? "0" + greenString : greenString;
      blueString = blueString.Length == 1 ? "0" + blueString : blueString;


      rgb = "#"
          + redString
          + greenString
          + blueString;

      lblRGB.Text = $"{rgb} ({r},{g},{b})";
      colorText = rgb;
      colorText2 = $"({r},{g},{b})";
      colorText3 = $"{{r:{r},g:{g},b:{b}}}";
      point = $"({mx},{my})";

      var x = mx + distance;
      var y = my + distance;
      if (x + this.Width > screenWidth) {
        x = mx - distance - this.Width;
      }

      if (y + this.Height > screenHeight) {
        y = my - distance - this.Height;
      }

      this.Location = new Point(x, y);


      pictureBox1.Image?.Dispose();
      pictureBox1.Image = (Image)CopyImage();


      if (!isChangedSizeOnce) {
        isChangedSizeOnce = true;
      }


    }

    private static Bitmap CopyImage() {

      Bitmap bt = new Bitmap(imgWidth / 4, imgHeight / 4);
      using (Graphics g = Graphics.FromImage(bt)) {
        g.CopyFromScreen(
            new Point(Cursor.Position.X - imgWidth / 8, Cursor.Position.Y - imgHeight / 8),
            new Point(0, 0),
            new Size(imgWidth / 4, imgHeight / 4)
            );
        IntPtr dc1 = g.GetHdc();
        g.ReleaseHdc(dc1);
      }
      return bt;
    }

    public void CopyRGB() {
      App.mainWindow.ResultHandler(new ResultBean() {
        Title = $"{IconFont.fastLogo} " + I18n.TLong(new Dictionary<string, string> { ["ko"] = "색상 추출",
          ["en"] = "Color picker", ["zh-CN"] = "取色", ["zh-TW"] = "取色",
          ["es"] = "Selector de color", ["ja"] = "色を取得", ["de"] = "Farbe auswählen",
          ["fr"] = "Prélever une couleur"
        }),
        Info = "   " + I18n.TLong(new Dictionary<string, string> { ["ko"] = "색상: ",
          ["en"] = "Color: ", ["zh-CN"] = "颜色: ", ["zh-TW"] = "顏色: ",
          ["es"] = "Color: ", ["ja"] = "色: ", ["de"] = "Farbe: ", ["fr"] = "Couleur: "
        }) + $"{colorText} {MarkdownRenderer.copyUi(colorText)}\n        {colorText2} {MarkdownRenderer.copyUi(colorText2)}\n        {colorText3} {MarkdownRenderer.copyUi(colorText3)}\n" +
          I18n.TLong(new Dictionary<string, string> { ["ko"] = "좌표: ",
            ["en"] = "Coordinates: ", ["zh-CN"] = "坐标: ", ["zh-TW"] = "座標: ",
            ["es"] = "Coordenadas: ", ["ja"] = "座標: ", ["de"] = "Koordinaten: ",
            ["fr"] = "Coordonnées: "
          }) + $"{point} {MarkdownRenderer.copyUi(point)}",
        IsLaterDisplay = false,
        Tag = "getColor",
      });
      this.timer1.Stop();
      pictureBox1.Image?.Dispose();
    }





    private void pictureBox1_Paint(object sender, PaintEventArgs e) {
      Graphics g = e.Graphics;
      g.DrawLine(new Pen(Color.DarkGreen), new PointF(pictureBox1.Width / 2, 0), new PointF(pictureBox1.Width / 2, pictureBox1.Height));
      g.DrawLine(new Pen(Color.DarkGreen), new PointF(0, pictureBox1.Height / 2), new PointF(pictureBox1.Width, pictureBox1.Height / 2));
    }

    private void GetColorForm_KeyDown(object sender, KeyEventArgs e) {
      var point = MousePosition;

      if (e.KeyCode == Keys.Down) {
        Mouse.MoveTo(new Point(point.X + 1, point.Y + 2));
      } else if (e.KeyCode == Keys.Up) {
        Mouse.MoveTo(new Point(point.X + 1, point.Y));
      } else if (e.KeyCode == Keys.Left) {
        Mouse.MoveTo(new Point(point.X, point.Y + 1));
      } else if (e.KeyCode == Keys.Right) {
        Mouse.MoveTo(new Point(point.X + 2, point.Y + 1));
      }
    }


    protected override void OnLostFocus(EventArgs e) {
      Runner.aThread = () => {
        Thread.Sleep(300);

        Runner.ThreadUI(App.mainWindow, () => {
          if (GetColorWindow.IsLoaded) GetColorWindow.Close();
          if (!IsDisposed) Close();
        });

      };



      base.OnLostFocus(e);
    }
  }
}
