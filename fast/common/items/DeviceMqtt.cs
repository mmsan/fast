using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace fast {
  /// <summary>Inventory-specific MQTT 3.1.1 client. Clean session, QoS 0, one peer, no credentials or retained data.</summary>
  internal sealed class DeviceMqtt : IDeviceChannel {
    private const int Port = 38948;
    private const int MaxPacketBody = DeviceProtocol.MaxFrame + 100;
    private readonly TcpClient connection;
    private readonly NetworkStream stream;
    private readonly byte[] requests, replies;
    private readonly CancellationTokenRegistration abort;

    /// <summary>Only a signed UDP advertisement for this exact local address can create a session.</summary>
    internal DeviceMqtt(IPAddress address, string id, CancellationToken cancellation) {
      connection = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendTimeout = 650, ReceiveTimeout = 650 };
      abort = cancellation.Register(connection.Close);
      try {
        cancellation.ThrowIfCancellationRequested();
        connection.Connect(address, Port);
        stream = connection.GetStream();
        string clientId = "FGI" + DeviceProtocol.Nonce().Substring(0, 20);
        string prefix = "fgi/1/" + id + "/";
        requests = Field(prefix + "requests/" + clientId);
        replies = Field(prefix + "replies/" + clientId);
        Write(0x10, Field("MQTT"), new byte[] { 4, 2, 0, 0 }, Field(clientId));
        if (!Read(0x20).SequenceEqual(new byte[] { 0, 0 })) throw new InvalidDataException();
        Write(0x82, new byte[] { 0, 1 }, replies, new byte[] { 0 });
        if (!Read(0x90).SequenceEqual(new byte[] { 0, 1, 0 })) throw new InvalidDataException();
      } catch { Dispose(); throw; }
    }

    /// <summary>Frame a bounded ASCII topic or client identifier as an MQTT string.</summary>
    private static byte[] Field(string text) {
      byte[] value = Encoding.ASCII.GetBytes(text);
      if (value.Length > 98) throw new InvalidDataException();
      return new byte[] { 0, (byte)value.Length }.Concat(value).ToArray();
    }

    /// <summary>Write one packet without DUP, retain, retransmission or protocol escalation.</summary>
    private void Write(byte header, params byte[][] parts) {
      int count = parts.Sum(x => x.Length);
      if (count > MaxPacketBody) throw new InvalidDataException();
      using var buffer = new MemoryStream(count + 3);
      buffer.WriteByte(header);
      if (count >= 128) {
        buffer.WriteByte((byte)(128 + count % 128));
        count /= 128;
      }
      buffer.WriteByte((byte)count);
      foreach (var part in parts) buffer.Write(part, 0, part.Length);
      stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Accept only the expected fixed header and canonical one- or two-byte remaining length.</summary>
    private byte[] Read(byte expected) {
      if (stream.ReadByte() != expected) throw new InvalidDataException();
      int count = stream.ReadByte();
      if (count >= 128) {
        int upper = stream.ReadByte();
        if (upper < 1 || upper >= 128) throw new InvalidDataException();
        count = (count % 128) + upper * 128;
      }
      if (count < 1 || count > MaxPacketBody) throw new InvalidDataException();
      var body = new byte[count];
      int offset = 0;
      while (offset < count) {
        int read = stream.Read(body, offset, count - offset);
        if (read == 0) throw new EndOfStreamException();
        offset += read;
      }
      return body;
    }

    /// <summary>Reject retained, duplicate, misrouted and oversized broker deliveries before signature verification.</summary>
    public byte[] Exchange(byte[] request, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      Write(0x30, requests, request);
      byte[] body = Read(0x30);
      if (body.Length <= replies.Length || body.Length > replies.Length + DeviceProtocol.MaxFrame ||
          !body.Take(replies.Length).SequenceEqual(replies)) throw new InvalidDataException();
      return body.Skip(replies.Length).ToArray();
    }

    /// <summary>Close the short-lived clean session; never resume through a subsequent connection.</summary>
    public void Dispose() {
      try {
        if (stream != null && stream.CanWrite) Write(0xe0);
      } catch (Exception e) when (e is IOException || e is ObjectDisposedException) {
        // The broker may already have closed the channel.
      } finally {
        abort.Dispose();
        connection.Close();
      }
    }
  }
}
