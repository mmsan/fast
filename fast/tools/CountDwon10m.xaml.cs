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

    [Tool(Name = "10分钟倒计时", NameTranslations = nameof(CountDown10m.CommandNames))]
    public partial class CountDown10m : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "10분 카운트다운",
          ["en"] = "10-minute countdown",
          ["zh-CN"] = "10分钟倒计时",
          ["zh-TW"] = "10分鐘倒數計時",
          ["es"] = "Cuenta regresiva de 10 minutos",
          ["ja"] = "10分カウントダウン",
          ["de"] = "10-Minuten-Countdown",
          ["fr"] = "Compte à rebours de 10 minutes",
        };

        public CountDown10m()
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
                Time = DateTime.Now.AddMinutes(10)
            };
            
            task.Cmd.WhatEnum = CmdWhatEnum.ShowMsgBox;
            task.Cmd.Executor = "10分钟倒计时完成!";
            task.Start();

            Close();
        }
    }
}
