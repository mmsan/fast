using System;
using System.Collections.Generic;
using System.Linq;

namespace FastContracts {
  public enum InputPositionOperation { Sort, Extract, Rename }

  /// <summary>Bounded caller-owned marker facts, with no executable command or window title.</summary>
  public sealed class InputPositionRequest {
    public InputPositionOperation Operation { get; set; }
    public string[] Markers { get; set; }
    public string[] ExistingPositions { get; set; }
    public bool[] Excluded { get; set; }
    public bool ExcludeAddedPositions { get; set; }
    public bool IsEditFastJs { get; set; }
    public bool IsTerminal { get; set; }
    public string[] OccupiedMarkers { get; set; }
    public int InitialCounter { get; set; }

    /// <summary>Checks marker counts and values before allocating derived position lists.</summary>
    public bool IsValid() {
      if (Operation < InputPositionOperation.Sort || Operation > InputPositionOperation.Rename ||
          Markers == null || Markers.Length > 4096 ||
          Markers.Any(marker => !Marker(marker))) return false;
      if (Operation == InputPositionOperation.Sort) return true;
      if (Operation == InputPositionOperation.Extract)
        return ExistingPositions != null && ExistingPositions.Length <= 4096 &&
          ExistingPositions.All(Marker) &&
          Excluded != null && Excluded.Length == Markers.Length;
      return OccupiedMarkers != null && OccupiedMarkers.Length <= 4096 &&
        OccupiedMarkers.All(Marker) &&
        InitialCounter >= 0 && InitialCounter <= 255 &&
        (long)Markers.Length * OccupiedMarkers.Length <= 100000;
    }

    /// <summary>Checks that a value is one bounded position marker.</summary>
    private static bool Marker(string value) {
      return value != null && value.Length >= 4 && value.Length <= 512 &&
        value.StartsWith("[[", StringComparison.Ordinal) && value.EndsWith("]]", StringComparison.Ordinal);
    }
  }

  /// <summary>Source-bound order, replacements or suffix counts for one marker batch.</summary>
  public sealed class InputPositionResponse {
    public int[] Order { get; set; }
    public int[] Suffixes { get; set; }
    public bool[] Included { get; set; }
    public int[] SuffixCounts { get; set; }
    public int FinalCounter { get; set; }

    /// <summary>Rejects Core output that could insert new marker text or select outside the request.</summary>
    public bool IsValid(InputPositionRequest request) {
      if (request == null || !request.IsValid()) return false;
      if (request.Operation == InputPositionOperation.Sort)
        return Order != null && Order.Length == request.Markers.Length &&
          Order.OrderBy(index => index).SequenceEqual(Enumerable.Range(0, Order.Length));
      if (request.Operation == InputPositionOperation.Extract) {
        if (Suffixes == null || Suffixes.Length != request.Markers.Length ||
            Included == null || Included.Length != request.Markers.Length) return false;
        for (var i = 0; i < request.Markers.Length; i++) {
          var suffix = Suffixes[i];
          if (suffix < -1 || suffix > 99 ||
              (request.Excluded[i] || request.IsEditFastJs || !Included[i]) && suffix != -1 ||
              request.Excluded[i] && Included[i]) return false;
        }
        return true;
      }
      if (SuffixCounts == null || SuffixCounts.Length != request.Markers.Length ||
          SuffixCounts.Any(count => count < 0 || count > request.OccupiedMarkers.Length) ||
          FinalCounter != ((request.InitialCounter + SuffixCounts.Sum()) & 255)) return false;
      return true;
    }
  }
}
