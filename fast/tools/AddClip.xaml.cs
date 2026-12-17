using System;
using System.Collections.Generic;
using System.Windows;
using fast.cmds;
using fast.loader;
using fast.utils;

namespace fast.tools {
  [Tool(Name = "添加快捷粘贴", Tip = "按名称保存并复用常用文字、图片",
    Tips = "标题填关键词，正文写粘贴内容，按 `Ctrl+S` 保存。\n在目标输入框输入关键词，按 `Shift+Space` 即可粘贴。",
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
