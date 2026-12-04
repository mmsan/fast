using System;
using System.IO;
using System.Runtime.Serialization.Json;

namespace FastContracts {
  public static class ContractJson {
    /// <summary>Serializes only the specified public data contract under the pipe size limit.</summary>
    public static byte[] Encode<T>(T value) {
      using (var stream = new BoundedContractStream()) {
        Serializer<T>().WriteObject(stream, value);
        if (stream.Length > ProtocolFrame.MaxPayload) throw new InvalidDataException("Contract too large.");
        return stream.ToArray();
      }
    }

    /// <summary>Reads a bounded data contract without dynamic CLR type resolution.</summary>
    public static T Decode<T>(byte[] payload) {
      if (payload == null || payload.Length > ProtocolFrame.MaxPayload)
        throw new InvalidDataException("Invalid contract length.");
      using (var stream = new MemoryStream(payload, false)) {
        var value = Serializer<T>().ReadObject(stream);
        if (!(value is T)) throw new InvalidDataException("Invalid contract.");
        return (T)value;
      }
    }

    /// <summary>Sets a finite object count independently of the wire byte bound.</summary>
    private static DataContractJsonSerializer Serializer<T>() {
      return new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings {
        // Semantic nodes include text nodes and fixed fields within the existing 100000 display-element limit.
        MaxItemsInObjectGraph = typeof(T) == typeof(MarkdownResponse) ? 8000000 : 4000000,
        UseSimpleDictionaryFormat = true
      });
    }

    /// <summary>Enforces the wire bound while encoding, before an oversized buffer can accumulate.</summary>
    private sealed class BoundedContractStream : MemoryStream {
      /// <summary>Rejects writes extending beyond the fixed protocol byte limit.</summary>
      public override void Write(byte[] buffer, int offset, int count) {
        if (count > ProtocolFrame.MaxPayload - Position) throw new InvalidDataException("Contract too large.");
        base.Write(buffer, offset, count);
      }

      /// <summary>Rejects a single byte beyond the fixed protocol byte limit.</summary>
      public override void WriteByte(byte value) {
        if (Position >= ProtocolFrame.MaxPayload) throw new InvalidDataException("Contract too large.");
        base.WriteByte(value);
      }
    }
  }
}
