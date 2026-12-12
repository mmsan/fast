using System;
using System.Collections.Generic;

namespace fast.cmds {
  [Serializable]
  class PyCmdBean {
    public int[] hasIndex { get; set; }
    public string file { get; set; }
    // Diagnostic caller attribution only; Python validates the target's own source ID.
    public object callerIdentity { get; set; }

    public string arguments { get; set; }
    public ClipbaordContent clipboard { get; set; }
    public double? d { get; set; }
    public double? d2 { get; set; }
    public Dictionary<int, string> ds { get; set; }
    public string has0 { get; set; }
    public string has1 { get; set; }
    public string has2 { get; set; }
    public string has3 { get; set; }
    public string has4 { get; set; }
    public string has5 { get; set; }
    public string has6 { get; set; }
    public string has7 { get; set; }
    public string has8 { get; set; }
    public string has9 { get; set; }
    public string has10 { get; set; }
    public string has11 { get; set; }
    public string has12 { get; set; }
    public string has13 { get; set; }
    public string has14 { get; set; }
    public string has15 { get; set; }
    public string has16 { get; set; }
    public string has17 { get; set; }
    public string has18 { get; set; }
    public string has19 { get; set; }
    public string has20 { get; set; }
    public string has21 { get; set; }
    public string has22 { get; set; }
    public string has23 { get; set; }
    public string has24 { get; set; }
    public string has25 { get; set; }
    public string has26 { get; set; }
    public string has27 { get; set; }
    public string has28 { get; set; }
    public string has29 { get; set; }
  }
}
