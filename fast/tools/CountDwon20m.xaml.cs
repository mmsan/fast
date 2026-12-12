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

namespace fast.tools
{

    [Tool(Name = "20分钟倒计时", NameTranslations = nameof(CountDown20m.CommandNames))]
    public partial class CountDown20m : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "20분 카운트다운",
          ["en"] = "20-minute countdown",
          ["zh-CN"] = "20分钟倒计时",
          ["zh-TW"] = "20分鐘倒數計時",
          ["es"] = "Cuenta regresiva de 20 minutos",
          ["ja"] = "20分カウントダウン",
          ["de"] = "20-Minuten-Countdown",
          ["fr"] = "Compte à rebours de 20 minutes",
        };

        public CountDown20m()
        {
            InitializeComponent();
            Loaded += GetPath_Loaded;
        }

        private void GetPath_Loaded(object sender, RoutedEventArgs e)
        {
            Hide();

            var task = new TaskBean()
            {
                Interval = intervalEnum.OnlyOne,
                Time = DateTime.Now.AddMinutes(20)
            };
            
            task.Cmd.WhatEnum = CmdWhatEnum.ShowMsgBox;
            task.Cmd.Executor = "20分钟倒计时完成!";
            task.Start();

            Close();
        }
    }
}
