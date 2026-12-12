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

    [Tool(Name = "定时(时间<string:8:8:8>,[提示内容<string>])", NameTranslations = nameof(Timer.CommandNames))]
    public partial class Timer : Window, IArgs
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "타이머(시간<string:8:8:8>,[메시지<string>])",
          ["en"] = "Timer(time<string:8:8:8>,[message<string>])",
          ["zh-CN"] = "定时(时间<string:8:8:8>,[提示内容<string>])",
          ["zh-TW"] = "定時(時間<string:8:8:8>,[提示內容<string>])",
          ["es"] = "Temporizador(tiempo<string:8:8:8>,[mensaje<string>])",
          ["ja"] = "タイマー(時間<string:8:8:8>,[メッセージ<string>])",
          ["de"] = "Timer(Zeit<string:8:8:8>,[Nachricht<string>])",
          ["fr"] = "Minuterie(temps<string:8:8:8>,[message<string>])",
        };

        public Timer()
        {
            InitializeComponent();
            Loaded += MLoaded;
        }

        private void MLoaded(object sender, RoutedEventArgs e)
        {
            Hide();

            Close();
        }

        private string timeStr;
        private int hour;
        private int minute;
        private int second;
        private string msg;

        /// <summary>
        /// arg1:1:20:30  arg2:提示内容
        /// </summary>
        /// <param name="args"></param>
        public void SetArgs(string[] args)
        {
            var arg1 = args[0]?.Split(':');
            if (arg1 != null)
            {
                try
                {
                    timeStr = args[0];
                    if (arg1.Length > 2)
                    {
                        second = Convert.ToInt32(arg1[arg1.Length - 1]);
                        minute = Convert.ToInt32(arg1[arg1.Length - 2]);
                        hour = Convert.ToInt32(arg1[arg1.Length - 3]);
                    }
                    else if (arg1.Length > 1)
                    {
                        second = Convert.ToInt32(arg1[arg1.Length - 1]);
                        minute = Convert.ToInt32(arg1[arg1.Length - 2]);
                    }
                    else
                    {
                        minute = Convert.ToInt32(arg1[arg1.Length - 1]);
                    }
                }
                catch (Exception)
                {
                    MessageBox.Show(string.Format(I18n.TLong(new Dictionary<string, string> { ["ko"] = "시간을 인식할 수 없습니다: {0}\n형식: 1:1:1 (1시 1분 1초에 실행)",
                        ["en"] = "Unrecognized time: {0}\nFormat: 1:1:1 (runs at 1:1:1)",
                        ["zh-CN"] = "时间无法识别:{0}\n格式 1:1:1(将在时间1:1:1执行)",
                        ["zh-TW"] = "無法識別時間:{0}\n格式 1:1:1(將在時間1:1:1執行)",
                        ["es"] = "No se reconoce la hora: {0}\nFormato: 1:1:1 (se ejecuta a las 1:1:1)",
                        ["ja"] = "時刻を認識できません: {0}\n形式: 1:1:1 (1:1:1 に実行)",
                        ["de"] = "Zeit nicht erkannt: {0}\nFormat: 1:1:1 (wird um 1:1:1 ausgeführt)",
                        ["fr"] = "Heure non reconnue : {0}\nFormat : 1:1:1 (exécution à 1:1:1)"
                    }), args[1]));

                }

                var msgSb = new StringBuilder();
                for (var i = 1; i < args.Length; i++)
                {
                    msgSb.Append(args[i]).Append(' ');
                }
                msg = msgSb.ToString().Trim();

            }

            Start();
        }



        public void Start()
        {
            Hide();
            var now = DateTime.Now;
            var task = new TaskBean()
            {
                Interval = intervalEnum.OnlyOne,
                Time =
                    new DateTime(now.Year, now.Month, now.Day, hour > 0 ? hour : now.Hour,
                        minute > 0 ? minute : now.Minute, second > 0 ? second : now.Second)
            };


            task.Cmd.WhatEnum = CmdWhatEnum.ShowMsgBox;
            task.Cmd.Executor = string.IsNullOrEmpty(msg) ? "定时(" + timeStr + ") 完成!" : msg;
            task.Start();

        }
    }
}
