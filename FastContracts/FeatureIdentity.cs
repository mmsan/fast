using System;
using System.Numerics;

namespace FastContracts {
  /// <summary>Feature UUID representation only. All authority and storage use the original lowercase D form.</summary>
  public static class FeatureIdentity {
    public static bool TryCanonical(string text, out string canonical) {
      canonical = null;
      if (text == null) return false;
      Guid id;
      if (text.Length == 36 || text.Length == 32) {
        var format = text.Length == 36 ? "D" : "N";
        for (var i = 0; i < text.Length; i++) {
          var c = text[i];
          if (format == "D" && (i == 8 || i == 13 || i == 18 || i == 23)) { if (c != '-') return false; }
          else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        }
        if (!Guid.TryParseExact(text, format, out id)) return false;
      } else if (text.Length == 22) {
        foreach (var c in text)
          if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + "=="); }
        catch (FormatException) { return false; }
        if (bytes.Length != 16 || Encode(bytes) != text) return false; // Enforce the unused padding bits and case.
        ReverseGuidFields(bytes);
        id = new Guid(bytes);
      } else return false;
      if (id == Guid.Empty) return false;
      canonical = id.ToString("D");
      return true;
    }

    public static string ToCompact(string text) {
      if (!TryCanonical(text, out var canonical)) throw new ArgumentException("Invalid feature UUID.", nameof(text));
      var bytes = Guid.ParseExact(canonical, "D").ToByteArray();
      ReverseGuidFields(bytes); // Guid's first 4/2/2 fields are little-endian; RFC UUID bytes are network order.
      return Encode(bytes);
    }

    private const string Base62Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Explicit Base62 source context only; TryCanonical retains legacy Base64url semantics.</summary>
    public static bool TryCanonicalBase62(string text, out string canonical) {
      canonical = null;
      if (text == null || text.Length != 22) return false;
      var number = BigInteger.Zero;
      foreach (var c in text) {
        var digit = Base62Alphabet.IndexOf(c);
        if (digit < 0) return false;
        number = number * 62 + digit;
      }
      if (number.IsZero || number >= (BigInteger.One << 128)) return false;
      var little = number.ToByteArray();
      var bytes = new byte[16];
      for (var i = 0; i < bytes.Length; i++) bytes[15 - i] = i < little.Length ? little[i] : (byte)0;
      ReverseGuidFields(bytes);
      canonical = new Guid(bytes).ToString("D");
      return true;
    }

    public static string ToBase62(string text) {
      if (!TryCanonical(text, out var canonical)) throw new ArgumentException("Invalid feature UUID.", nameof(text));
      var bytes = Guid.ParseExact(canonical, "D").ToByteArray();
      ReverseGuidFields(bytes);
      Array.Reverse(bytes);
      var positive = new byte[17];
      Array.Copy(bytes, positive, bytes.Length);
      var number = new BigInteger(positive);
      var result = new char[22];
      for (var i = result.Length - 1; i >= 0; i--) {
        number = BigInteger.DivRem(number, 62, out var remainder);
        result[i] = Base62Alphabet[(int)remainder];
      }
      return new string(result);
    }

    public static string NewBase62Id() => ToBase62(Guid.NewGuid().ToString("D"));

    /// <summary>Match aliases of a registered UUID without guessing a compact token's encoding.</summary>
    public static bool MatchesCompactQuery(string canonicalId, string query) =>
      query != null && query.Length == 22 && TryCanonical(canonicalId, out var canonical) &&
      (string.Equals(ToBase62(canonical), query, StringComparison.Ordinal) ||
       string.Equals(ToCompact(canonical), query, StringComparison.Ordinal));

    public static string NewId() => ToCompact(Guid.NewGuid().ToString("D"));
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static void ReverseGuidFields(byte[] bytes) {
      Array.Reverse(bytes, 0, 4); Array.Reverse(bytes, 4, 2); Array.Reverse(bytes, 6, 2);
    }
  }
}
