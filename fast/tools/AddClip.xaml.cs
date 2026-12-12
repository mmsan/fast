using System;
using System.Collections.Generic;
using System.Windows;
using fast.cmds;
using fast.loader;
using fast.utils;

namespace fast.tools {
  [Tool(Name = "添加快捷粘贴", Tip = "按名称保存并复用常用文字、图片",
    Tips = "运行后打开编辑器：F24 选区预填正文，名称参数预填标题；`Ctrl+S` 保存，`F2` 编辑。\n在目标输入框键入标题，按 `Shift+Space` 粘贴；支持图片的应用也可接收图片。",
    SearchAliases = new[] { "剪切板", "Clipboard", "클립보드", "剪貼簿", "クリップボード",
      "Portapapeles", "Zwischenablage", "Presse-papiers" }, canArgs = true)]
  public partial class AddClip : Window, IArgs {
    private string requestedTitle;

    public AddClip() {
      InitializeComponent();
      Loaded += MLoaded;
    }

    private void MLoaded(object sender, RoutedEventArgs e) {
      var title = requestedTitle ?? App.mainWindow.Arguments ?? "";
      var selectedText = App.mainWindow.TakeF24SelectionForClip() ?? "";
      Hide();
      Close();
      ClipEditer.OpenNew(title, selectedText);
    }

    public void SetArgs(string[] args) {
      // RunTool's second argument preserves the rest of the title, including spaces.
      requestedTitle = args == null ? "" : string.Join(" ", args);
    }
  }
}
