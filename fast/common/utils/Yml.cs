using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using fast;
using fast.common.utils;
using ServiceStack.Common;
using YamlDotNet.RepresentationModel;

namespace fast.utils {
  class Yml {
    private YamlMappingNode mapping;
    private string filePath;
    private bool isFileExists;
    private bool isBeQuiet;
    

    public Yml(string filePath,bool isBeQuiet=false) {
      FileInfo file = new FileInfo(filePath);
      this.filePath = filePath;
      if (!file.Exists && !isBeQuiet) {
        Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "파일을 찾을 수 없습니다 [{0}]", ["en"] = "File not found [{0}]", ["zh-CN"] = "文件不存在[{0}]",
          ["zh-TW"] = "找不到檔案[{0}]", ["es"] = "No se encontró el archivo [{0}]",
          ["ja"] = "ファイルが見つかりません [{0}]", ["de"] = "Datei nicht gefunden [{0}]",
          ["fr"] = "Fichier introuvable [{0}]"
        }), filePath));
        return;
      }

      this.isBeQuiet = isBeQuiet;
      isFileExists = true;
      var yaml = new YamlStream();

      var encode = Encoding.UTF8;
      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        encode = EncodingType.GetType(file.FullName);
      }
      using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        using (var sr = new StreamReader(fs, encode)) {
          
          yaml.Load(sr);
          
        }
      }

      if (yaml.Documents.Count > 0) mapping = (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    /// <summary>
    /// 获取值:
    /// 1. string
    /// 2. list: YamlSequenceNode
    /// 3. map: YamlMappingNode
    /// </summary>
    /// <param name="key">XXX.XXX(空 → rootNode)</param>
    /// <param name="parentNode">map, 不指定为 rootNot</param>
    /// <returns></returns>
    public object Get(string key, YamlMappingNode parentNode = null) {

      if (key.IsNullOrEmpty()) {
        return mapping;
      }

      if (mapping == null && !isBeQuiet) {
        if (!isFileExists)
        {
          Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "[{0}]을(를) 읽을 수 없습니다. 파일을 찾을 수 없습니다 [{1}]", ["en"] = "[{0}] could not be read; file not found [{1}]",
            ["zh-CN"] = "[{0}]读取失败, 文件不存在[{1}]",
            ["zh-TW"] = "[{0}]讀取失敗, 找不到檔案[{1}]",
            ["es"] = "No se pudo leer [{0}]; no se encontró el archivo [{1}]",
            ["ja"] = "[{0}]を読み込めません。ファイルが見つかりません [{1}]",
            ["de"] = "[{0}] konnte nicht gelesen werden; Datei nicht gefunden [{1}]",
            ["fr"] = "Impossible de lire [{0}] ; fichier introuvable [{1}]"
          }), key, filePath));
        }
        else
        {
          Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "[{0}]을(를) 읽을 수 없습니다. 파일이 비어 있습니다 [{1}]", ["en"] = "[{0}] could not be read; file is empty [{1}]",
            ["zh-CN"] = "[{0}]读取失败, 文件为空[{1}]",
            ["zh-TW"] = "[{0}]讀取失敗, 檔案為空[{1}]",
            ["es"] = "[{0}] no se pudo leer; el archivo está vacío [{1}]",
            ["ja"] = "[{0}]を読み込めません。ファイルが空です [{1}]",
            ["de"] = "[{0}] konnte nicht gelesen werden; Datei ist leer [{1}]",
            ["fr"] = "Impossible de lire [{0}] ; le fichier est vide [{1}]"
          }), key, filePath));
        }
        return null;
      }
      try {
        if (key.Contains(".")) {

          var prentKey = key.Substring(0, key.IndexOf("."));
          var surplusKey = key.Substring(key.IndexOf(".") + 1);
          var parent = (YamlMappingNode)(parentNode ?? mapping).Children[new YamlScalarNode(prentKey)];
          return Get(surplusKey, parent);
        }

        var data = (parentNode ?? mapping).Children[new YamlScalarNode(key)];
        if (data.NodeType == YamlNodeType.Scalar) {
          return data.ToString(); // string
        }
        return data;
      }
      catch (Exception e) {
        if (!isBeQuiet)
        {
          Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "YAML 읽기 오류 [{0}]:\n{1}", ["en"] = "YAML read error [{0}]:\n{1}", ["zh-CN"] = "YAML 读取异常[{0}]:\n{1}",
            ["zh-TW"] = "YAML 讀取例外[{0}]:\n{1}", ["es"] = "Error al leer YAML [{0}]:\n{1}",
            ["ja"] = "YAML 読み込みエラー [{0}]:\n{1}",
            ["de"] = "YAML-Lesefehler [{0}]:\n{1}", ["fr"] = "Erreur de lecture YAML [{0}] :\n{1}"
          }), key, e.StackTrace));
        }

        return null;
      }
    }

    /// <summary>
    /// 获取属性名
    /// </summary>
    /// <param name="key">指定父属性</param>
    /// <returns></returns>
    public List<string> GetKeys(string key)
    {
      var parentNode=Get(key) as YamlMappingNode;

      List<string> results = new List<string>();
      
      if (parentNode!=null)
      {
        foreach (var entry in parentNode.Children) {
          results.Add(((YamlScalarNode)entry.Key).Value);
        }
      }

      return results;
    }
  }
}
