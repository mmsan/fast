using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using fast.cmds;
using fast.utils;
using Cmd = fast.utils.Cmd;
using Path = System.IO.Path;

namespace fast.tools
{
    /// <summary>
    /// Confuse.xaml 的交互逻辑
    /// </summary>
//    [Tool(Name = "混淆", IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
    public partial class Confuse : Window
    {
        public Confuse()
        {
            InitializeComponent();
            Loaded += GetPath_Loaded;
        }

        private void GetPath_Loaded(object sender, RoutedEventArgs e)
        {
            Hide();

            InputKeys.Input("ctrl c");

            Runner.aThread = () =>
            {
                Mix();
            };
        }



        private void Mix()
        {
            Runner.ThreadUI(this, () =>
            {
                string path = "";

                if (Clipboard.ContainsData(DataFormats.FileDrop))
                {

                    var d = Clipboard.GetData(DataFormats.FileDrop) as string[];
                    if (d != null)
                    {
                        path = d[0];
                    }

                    if (!string.IsNullOrEmpty(path))
                    {
                        if (Path.GetExtension(path) == ".exe")
                        {
                            Cmd.RunCmd("hx " + path);
                        }
                        else
                        {
                            Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "난독화하지 못했습니다. 선택한 파일은 EXE 파일이 아닙니다\n",
                                ["en"] = "Obfuscation failed: the selected file is not an EXE file\n",
                                ["zh-CN"] = "混淆失败:选中的不是exe文件\n",
                                ["zh-TW"] = "混淆失敗:選取的不是 EXE 檔案\n",
                                ["es"] = "Error de ofuscación: el archivo seleccionado no es un archivo EXE\n",
                                ["ja"] = "難読化に失敗しました: 選択したファイルは EXE ではありません\n",
                                ["de"] = "Verschleierung fehlgeschlagen: Die ausgewählte Datei ist keine EXE-Datei\n",
                                ["fr"] = "Échec de l’obfuscation : le fichier sélectionné n’est pas un fichier EXE\n"
                            }) + path);
                        }
                    }
                    else
                    {
                        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "난독화하지 못했습니다. EXE 경로를 읽을 수 없습니다.",
                            ["en"] = "Obfuscation failed: could not read the EXE path.",
                            ["zh-CN"] = "混淆失败:读取exe路径失败!",
                            ["zh-TW"] = "混淆失敗:無法讀取 EXE 路徑!",
                            ["es"] = "Error de ofuscación: no se pudo leer la ruta del EXE.",
                            ["ja"] = "難読化に失敗しました: EXE のパスを読み取れませんでした。",
                            ["de"] = "Verschleierung fehlgeschlagen: Der EXE-Pfad konnte nicht gelesen werden.",
                            ["fr"] = "Échec de l’obfuscation : impossible de lire le chemin de l’EXE."
                        }));
                    }

                    Close();
                }

                else
                {
                    Runner.aThread = () =>
                    {
                        Thread.Sleep(100);
                        Mix();
                    };
                }
            });
        }
    }
}
