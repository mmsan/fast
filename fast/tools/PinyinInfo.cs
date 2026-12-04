using fast.cmds;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using fast.utils;
using System.Text.RegularExpressions;
using System.Net;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Windows.Markup;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Input;
using fast.common.utils;
using ServiceStack.Common;
using InputKeys = fast.utils.InputKeys;
using Keyboard = fast.utils.Keyboard;
using YamlDotNet.Core.Tokens;
using FastContracts;

namespace fast.tools {
  [Tool(Name = "拼音(改进|优化)",Tips = "显示需要优化拼音词")]
  public class PinyinInfo : ITool {
    public void getToneFromBaidu() {
      var file = "d:\\tong-baidu.txt";
      var encode = EncodingType.GetType(file);

      List<string> words = new List<string>();
      List<string> wordss = new List<string>();
      int i = 0;


      DateTime timeLastLog = DateTime.MinValue;
      Dictionary<string, string> pys = new Dictionary<string, string>();
      List<string> ls = new List<string>();

      void toJs() {
        PublishRequest.of("toneBaidu", ls.ToJson(), (dict) => {
          for (var j = 0; j < ls.Count; j++) {
            var key = ls[j];

            if (dict != null && dict.ContainsKey(key)) {
              pys[key] = dict[key].ToString();
            }


            i++;
            if (DateTime.Now.Subtract(timeLastLog).TotalMilliseconds > 1000) {
              timeLastLog = DateTime.Now;
              Log.Info(string.Format(I18n.T("完成: {0}"), i), GetType().Name,
                IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"), false);
            }
          }

          lock (ls) {
            ls.Clear();
          }
        });
      }

      using (StreamReader streamReader = new StreamReader(file, encode)) {
        string input;

        while ((input = streamReader.ReadLine()) != null) {
          input = input[0].ToString();
          lock (ls) {
            if (ls.Count < 10) {
              ls.Add(input);
              continue;
            }

            ls.Add(input);
          }

          toJs();
          DateTime t_ = DateTime.Now;
          while (ls.Count > 0) {
            if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) {
              t_ = DateTime.Now;
              if (ls.Count > 0) {
                toJs();
              }
            }

            Thread.Sleep(1);
          }
        }
      }

      if (ls.Count > 0) {
        toJs();

        DateTime t_ = DateTime.Now;
        while (ls.Count > 0) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) {
            t_ = DateTime.Now;
            if (ls.Count > 0) {
              toJs();
            }
          }

          Thread.Sleep(1);
        }
      }

      StringBuilder pysSb = new StringBuilder();

      foreach (var pair in pys) {
        var k = pair.Key;
        var v = pair.Value;
        var vv = new HashSet<string>(Regex.Split(v, @"\s+"));

        if (vv.Count > 1) {
          pysSb.Append(k);
          pysSb.Append(" ");
          pysSb.Append(vv.Join(" "));
          pysSb.Append("\n");
        }
      }


      using (StreamWriter writer = new StreamWriter("d:\\tong-from-baidu.txt")) {
        writer.Write(pysSb);
      }
    }


    public void getToneWordFromBaidu() {
      List<string> words = new List<string>();
      List<string> wordss = new List<string>();
      int i = 0;


      DateTime timeLastLog = DateTime.MinValue;
      Dictionary<string, string> wordsOfPinyin = new Dictionary<string, string>();
      List<string> ls = new List<string>();

      void toJs() {
        PublishRequest.of("toneWordBaidu", ls.ToJson(), (dict) => {
          for (var j = 0; j < ls.Count; j++) {
            var key = ls[j];
            if (dict != null && dict.ContainsKey(key)) {
              wordsOfPinyin[key] = dict[key].ToString();
            }

            i++;
            if (DateTime.Now.Subtract(timeLastLog).TotalMilliseconds > 1000) {
              timeLastLog = DateTime.Now;
              Log.Info(string.Format(I18n.T("完成: {0}"), i), GetType().Name,
                IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"), false);
            }
          }

          lock (ls) {
            ls.Clear();
          }
        });
      }


      foreach (var v in Pinyin.cnCharDicTone.Keys) {
        lock (ls) {
          if (ls.Count < 10) {
            ls.Add(v.ToString());
            continue;
          }

          ls.Add(v.ToString());
        }

        toJs();
        DateTime t_ = DateTime.Now;
        while (ls.Count > 0) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) {
            t_ = DateTime.Now;
            if (ls.Count > 0) {
              toJs();
            }
          }

          Thread.Sleep(1);
        }
      }


      if (ls.Count > 0) {
        toJs();

        DateTime t_ = DateTime.Now;
        while (ls.Count > 0) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) {
            t_ = DateTime.Now;
            if (ls.Count > 0) {
              toJs();
            }
          }

          Thread.Sleep(1);
        }
      }

      Pinyin.toneWords = new Dictionary<char, Dictionary<int, HashSet<string>>>();

      int n = 0;
      int mm = 0;
      var pendingWords = new List<PinyinWord>();
      StringBuilder pysSb = new StringBuilder();
      foreach (var pair in wordsOfPinyin) {
        var k = pair.Key;
        var v = pair.Value;

        List<string> vv = new List<string>();
        foreach (var el in Regex.Split(v, @",")) {
          var it = Regex.Split(el, @"\s+");
          var py = it[0];
          py = Regex.Replace(py, @"r$", "");
          var word = it[1];
          // if(py == defaultPy) {
          // } else {
          //   var p = PinyinHelper.GetPinyin(word);
          //
          //   var p2 = DB.GetValueFromHash("pinyin", word);
          //   if(p != p2) {
          //     DB.SetEntryInHash("pinyinPlusNotDefault", word, p2);
          //   }
          // }

          n++;
          mm++;
          pendingWords.Add(new PinyinWord { Character = k[0], Word = word, Pronunciation = py });
          if (pendingWords.Count == 256) {
            Pinyin.AddWords(pendingWords);
            pendingWords.Clear();
          }
          vv.Add($"{py} {word}");
        }

        if (v.Length > 1) {
          pysSb.Append(k);
          pysSb.Append(" ");
          pysSb.Append(vv.Join(","));
          pysSb.Append("\n");
        }
      }

      if (pendingWords.Count > 0) Pinyin.AddWords(pendingWords);


      StringBuilder toneWordDefaultSb = new StringBuilder();
      foreach (var pair in Pinyin.toneWords) {
        var k = pair.Key;
        var v = pair.Value;

        toneWordDefaultSb.Append(k);
        toneWordDefaultSb.Append('\n');
        foreach (var pair2 in v) {
          var k2 = pair2.Key;
          var v2 = pair2.Value;


          toneWordDefaultSb.Append(k2);
          toneWordDefaultSb.Append(" ");
          toneWordDefaultSb.Append(v2.Join(","));
          toneWordDefaultSb.Append("\n");
        }
      }


      using (StreamWriter writer = new StreamWriter("d:\\tone-word-default.txt")) {
        writer.Write(toneWordDefaultSb);
      }


      using (StreamWriter writer = new StreamWriter("d:\\tong-word-baidu.txt")) {
        writer.Write(pysSb);
      }


      try {
        using (FileStream fs = File.Create("d:\\tone-words-default.data")) {
          BinaryFormatter bf = new BinaryFormatter();
          bf.Serialize(fs, Pinyin.toneWords);
        }

        using (FileStream fs = File.Open("d:\\tone-words-default.data", FileMode.Open)) {
          BinaryFormatter bf = new BinaryFormatter();
          var toneWords = (Dictionary<char, Dictionary<int, HashSet<string>>>)bf.Deserialize(fs);
          int m = 0;
          foreach (var v in toneWords.Values) {
            foreach (var vv in v.Values) {
              m += vv.Count;
            }
          }
        }
      } catch (Exception) {
      }
    }


    public void Main() {
      var info = "";
      bool has = false;
      var maybeErr = Pinyin.pinyinMaybeErr;
      var counts = Pinyin.pinyinCountMaybeErr;
      if (maybeErr.Count > 0) {
        var keys = new List<string>(counts.Keys);
        keys.Sort((a, b) => {
          // return: -1:不交换   1:交换
          return counts[b] - counts[a];
        });


        info += I18n.T("以下拼音可能有误 (__n__):") + "\n";
        info += "----------------------------------\n";

        int n = 0;
        foreach (var k in keys) {
          if (counts[k] > (n > 50 ? 2 : 1)) {
            n++;
            has = true;
            info += k + " " + maybeErr[k].Join(" ") + "\n";
          }
        }

        info = Regex.Replace(info, @"\(__n__\)", $"({n})");


        if (has) {
          App.mainWindow?.ResultHandler(new ResultBean {
            Title = IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"),
            Info = info,
            Tag = GetType().Name,
            IsPlainText = true
          });
        }
      }

      if (!has) {
          Log.Info(I18n.T("无需改进"), GetType().Name, IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"), true);
      }
    }


    private void Spider() {
      int i = 0;
      DateTime timeLastLog = DateTime.MinValue;
      Dictionary<string, string> pys = new Dictionary<string, string>();
      List<string> ls = new List<string>();

      List<string> tasks = new List<string>();
      foreach (var input in tasks) {
        lock (ls) {
          if (ls.Count < 10) {
            ls.Add(input);
            continue;
          }

          ls.Add(input);
        }

        void toJs() {
          PublishRequest.of("pinyinNotToneBaidu", ls.ToJson(), dict => {
            for (var j = 0; j < ls.Count; j++) {
              var key = ls[j];

              if (dict.ContainsKey(key)) {
                pys[key] = dict[key].ToString();
              }


              i++;
              if (DateTime.Now.Subtract(timeLastLog).TotalMilliseconds > 1000) {
                timeLastLog = DateTime.Now;
                Log.Info(string.Format(I18n.T("完成: {0}"), i), GetType().Name,
                  IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"));
              }
            }

            lock (ls) {
              ls.Clear();
            }
          });
        }


        toJs();
        DateTime t_ = DateTime.Now;
        while (ls.Count > 0) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) {
            t_ = DateTime.Now;
            if (ls.Count > 0) {
              toJs();
            }
          }

          Thread.Sleep(1);
        }
      }


      Log.Info(string.Format(I18n.T("全部完成: {0}"), i), GetType().Name,
        IconFont.fastLogo + " " + I18n.T("拼音(改进|优化)"), false);
    }

    private static void adds() {
      var dictFile = new FileInfo("d:\\adds_.txt");
      List<string> lines = new List<string>();
      List<string> others = new List<string>();
      List<string> notEasys = new List<string>();
      if (dictFile.Exists) {
        var file = dictFile.FullName;
        var encode = EncodingType.GetType(file);
        int n = 0;
        using (StreamReader streamReader = new StreamReader(file, encode)) {
          string input;
          while ((input = streamReader.ReadLine()) != null) {
            input = input.Trim();
            if (input.StartsWith("#")) continue;


            var zhs = "";
            var pys = "";
            bool isZhOver = false;
            for (var i = 0; i < input.Length; i++) {
              var el = input[i];

              if (!isZhOver) {
                if (el == ' ' || el == '　') {
                  isZhOver = true;
                }

                if (!isZhOver) {
                  zhs += el;
                }
              } else {
                pys += el;
              }
            }

            pys = pys.TrimStart();

            try {
              var ss = Regex.Split(pys, @"\s+");
              if (!string.IsNullOrWhiteSpace(zhs) && ss.Length > 0) {
                bool hasAdd = false;
                for (var i = 0; i < zhs.Length; i++) {
                  var zh = zhs[i];
                  bool has = true;
                  if (!Pinyin.cnCharDicTone.TryGetValue(zh, out var ps)) {
                    if (!Pinyin.cnCharDicToneOther.TryGetValue(zh, out ps)) {
                      has = false;
                    }
                  }

                  if (has) {
                    if (ps.Contains(ss[i])) {
                      hasAdd = true;
                      Pinyin.AddWord(zh, zhs, ss[i]);
                    }
                  }
                }


                if (hasAdd) {
                  n++;
                }
              }
            } catch (Exception) {
            }
          }
        }
      }


      using (FileStream fs = File.Create("d:\\tone-words-default.data")) {
        BinaryFormatter bf = new BinaryFormatter();
        bf.Serialize(fs, Pinyin.toneWords);
      }
    }


    private static void getTong() {
      Dictionary<string, string[]> tongs = new Dictionary<string, string[]>();
      var file = "d:\\tong.txt";
      var encode = EncodingType.GetType(file);
      using (StreamReader streamReader = new StreamReader(file, encode)) {
        string input;
        while ((input = streamReader.ReadLine()) != null) {
          if (!input.Contains("【")) continue;

          var zh = input[0].ToString();
          var regex = new Regex(@"【(?<pinyin>.+?)】(?<more>[^【]+)");
          var match = regex.Match(input);
          HashSet<string> pys = new HashSet<string>();
          while (match.Success) {
            var pinyin = match.Groups["pinyin"].Value;
            var more = match.Groups["more"].Value;

            bool isFirstName = false;
            if (!more.Trim().Contains(" ")) {
              if (more == "姓氏" || more == "姓" + zh || more == zh + "姓") {
                isFirstName = true;
              }
            }

            if (!isFirstName) {
              pinyin = FixPinyin(pinyin);


              pys.Add(pinyin);
            }

            match = match.NextMatch();
          }

          if (pys.Count > 1) {
            tongs[zh] = pys.ToArray();
          }
        }
      }


      StringBuilder tongsSb = new StringBuilder();

      foreach (var pair in tongs) {
        var k = pair.Key;
        var v = pair.Value;
        tongsSb.Append(k);
        tongsSb.Append(" ");
        tongsSb.Append(v.ToList().Join(" "));
        tongsSb.Append("\n");
      }

      using (FileStream fs = File.Create("d:\\tong2")) {
        BinaryFormatter bf = new BinaryFormatter();
        bf.Serialize(fs, tongs);
      }

      using (StreamWriter writer = new StreamWriter("d:\\tong2.txt")) {
        writer.Write(tongsSb);
      }
    }


    /// <summary>
    /// 修正拼音字符串，使之标准化。
    /// </summary>
    /// <param name="pinyin">待处理字符串</param>
    /// <param name="forWord">指示是否是一组拼音</param>
    /// <returns>处理后的字符串</returns>
    public static string FixPinyin(string pinyin, bool forWord = false) {
      if (String.IsNullOrEmpty(pinyin)) {
        return null;
      }

      pinyin = pinyin.Trim();
      char[] chars = pinyin.ToCharArray();
      int length = chars.Length;
      int tone = chars[length - 1] - '1';
      if (tone > -1 && tone < 5) {
        length--;
      }

      for (int i = 0; i < chars.Length; i++) {
        char ch = chars[i];

        //大写转小写
        if (ch >= 'A' && ch <= 'Z') {
          chars[i] = ch = (char)('a' + ch - 'A');
        }

        //全角转半角
        if (ch >= 'ａ' && ch <= 'ｚ') {
          chars[i] = ch = (char)('a' + ch - 'ａ');
        }

        if (ch >= 'Ａ' && ch <= 'Ｚ') {
          chars[i] = ch = (char)('a' + ch - 'Ａ');
        }

        switch (ch) {
          case 'a':
          case 'ā':
          case 'á':
          case 'ă':
          case 'ǎ':
          case 'à':
          case 'ɑ':
            chars[i] = 'a';
            break;
          case 'o':
          case 'ō':
          case 'ó':
          case 'ŏ':
          case 'ǒ':
          case 'ò':
            chars[i] = 'o';
            break;
          case 'e':
          case 'ē':
          case 'é':
          case 'ĕ':
          case 'ě':
          case 'è':
            chars[i] = 'e';
            break;
          case 'i':
          case 'ī':
          case 'í':
          case 'ĭ':
          case 'ǐ':
          case 'ì':
            chars[i] = 'i';
            break;
          case 'u':
          case 'ū':
          case 'ú':
          case 'ŭ':
          case 'ǔ':
          case 'ù':
            chars[i] = 'u';
            break;
          case 'v':
          case 'ü':
          case 'ǖ':
          case 'ǘ':
          case 'ǚ':
          case 'ǜ':
            if (i + 1 < length) {
              switch (chars[i + 1]) {
                case 'n':
                case 'e':
                case 'ē':
                case 'é':
                case 'ĕ':
                case 'ě':
                case 'è':
                case ' ':
                case '	':
                  chars[i] = 'u';
                  break;
                default:
                  chars[i] = 'v';
                  break;
              }
            } else {
              chars[i] = 'v';
            }

            break;
          case 'ń':
          case 'ň':
          case 'ǹ':
            chars[i] = 'n';
            break;
          case 'ḿ':
          case '':
            chars[i] = 'm';
            break;
          case 'ɡ':
            chars[i] = 'g';
            break;
          case ' ':
          case '	':
            chars[i] = ' ';
            break;
        }

        if (chars[i] < 'a' || chars[i] > 'z') {
          chars[i] = ' ';
        }
      }

      if (forWord) {
        return Regex.Replace(new string(chars, 0, length), @"\s{2,}", " ").Trim();
      }

      return Regex.Replace(new string(chars, 0, length), @"\s+", String.Empty);
    }
  }
}
