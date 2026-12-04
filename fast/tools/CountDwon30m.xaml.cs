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

    [Tool(Name = "30分钟倒计时", NameTranslations = nameof(CountDown30m.CommandNames))]
    public partial class CountDown30m : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "30분 카운트다운",
          ["en"] = "30-minute countdown",
          ["zh-CN"] = "30分钟倒计时",
          ["zh-TW"] = "30分鐘倒數計時",
          ["es"] = "Cuenta regresiva de 30 minutos",
          ["ja"] = "30分カウントダウン",
          ["de"] = "30-Minuten-Countdown",
          ["fr"] = "Compte à rebours de 30 minutes",
        };

        public CountDown30m()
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
                Time = DateTime.Now.AddMinutes(30)
            };
            
            task.Cmd.WhatEnum = CmdWhatEnum.ShowMsgBox;
            task.Cmd.Executor = "30分钟倒计时完成!";
            task.Start();

            Close();
        }
    }
}
