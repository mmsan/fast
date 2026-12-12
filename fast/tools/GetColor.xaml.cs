using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shapes;
using fast.cmds;
using fast.sys;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Mouse = fast.utils.Mouse;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;


namespace fast.tools {
  /// <summary>
  /// GetColor.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "屏幕-取色 颜色 .qs", NameTranslations = nameof(GetColor.CommandNames))]
  public partial class GetColor : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "화면-색상 추출 색상 .qs",
      ["en"] = "Screen-color picker Color .qs",
      ["zh-CN"] = "屏幕-取色 颜色 .qs",
      ["zh-TW"] = "螢幕-取色 顏色 .qs",
      ["es"] = "Pantalla-selector de color Color .qs",
      ["ja"] = "画面-色取得 色 .qs",
      ["de"] = "Bildschirm-Farbe wählen Farbe .qs",
      ["fr"] = "Écran-sélecteur de couleur Couleur .qs",
    };

    private GetColorForm rgbForm;
    public GetColor() {
      InitializeComponent();
      Closed += _Closed;

      var point = System.Windows.Forms.Control.MousePosition;
      Left = (point.X/ App.screenScaleSys - Width / 2.0) ;
      Top = (point.Y / App.screenScaleSys- Height / 2.0) ;
      Loaded += GetColor_Loaded;
    }

    private void _Closed(object sender, EventArgs e) {
      mh.UnHook();
    }
    MouseHook mh;
    private void GetColor_Loaded(object sender, RoutedEventArgs e) {
      mh = new MouseHook();
      mh.SetHook();
      mh.MouseMoveEvent += Mh_MouseMoveEvent;

      rgbForm = new GetColorForm();
      rgbForm.GetColorWindow = this;
      rgbForm.Show();

      Show();
    }
    private void Mh_MouseMoveEvent(object sender, System.Windows.Forms.MouseEventArgs e) {

      F.Throttle(() => {
        F.RunUI(() => {
          Left = (e.Location.X/ App.screenScaleSys - Width / 2.0) ;
          Top = (e.Location.Y/ App.screenScaleSys - Height / 2.0) ;
        });
      }, 20);

    }


    private void GetColor_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      rgbForm.CopyRGB();
      rgbForm.Close();
      Close();
    }


    private void GetColor_OnKeyDown(object sender, KeyEventArgs e) {


    }
  }
}
