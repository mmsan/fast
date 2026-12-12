using System;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast.utils {
  /// <summary>Preserves the default playback endpoint's audio state while the screen is off.</summary>
  public static class SystemAudio {
    private static readonly object Sync = new object();
    private const string SnapshotKey = "__screenOffAudioSnapshot";

    /// <summary>Mutes on screen-off and restores the original endpoint's volume and mute on screen-on.</summary>
    /// <remarks>The durable snapshot survives restart and failed changes so the caller can retry.</remarks>
    public static void SetScreenOff(bool screenOff) {
      lock (Sync) {
        JObject snapshot;
        using (var db = F.GetDbClient()) {
          var json = db.Get<string>(SnapshotKey);
          snapshot = json == null ? null : ParseSnapshot(json);
        }
        if (!screenOff && snapshot == null) return;

        IMMDeviceEnumerator enumerator = null;
        IMMDevice device = null;
        object activated = null;
        try {
          enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
          if (snapshot == null)
            enumerator.GetDefaultAudioEndpoint(0, 1, out device); // eRender, eMultimedia
          else
            enumerator.GetDevice(snapshot.Value<string>("EndpointId"), out device);
          Guid volumeInterface = typeof(IAudioEndpointVolume).GUID;
          device.Activate(ref volumeInterface, 23, IntPtr.Zero, out activated); // CLSCTX_ALL
          var endpoint = (IAudioEndpointVolume)activated;
          if (snapshot == null) {
            device.GetId(out string endpointId);
            endpoint.GetMasterVolumeLevelScalar(out float volume);
            endpoint.GetMute(out bool muted);
            snapshot = new JObject {
              ["EndpointId"] = endpointId, ["Volume"] = volume, ["Muted"] = muted
            };
            var bytes = Encoding.UTF8.GetBytes(snapshot.ToString(Formatting.None));
            SqliteStore.ProtectedTransaction((db, transaction) => {
              SqliteStore.WriteProtectedBlob(db, transaction, SnapshotKey, bytes);
              return true;
            });
          }
          Guid context = Guid.Empty;
          if (screenOff) {
            endpoint.SetMute(true, ref context);
          } else {
            endpoint.SetMasterVolumeLevelScalar(snapshot.Value<float>("Volume"), ref context);
            endpoint.SetMute(snapshot.Value<bool>("Muted"), ref context);
            SqliteStore.ProtectedTransaction((db, transaction) => {
              using (var command = db.CreateCommand()) {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM store_strings WHERE name=@name; DELETE FROM store_keys WHERE name=@name";
                command.Parameters.AddWithValue("@name", SnapshotKey);
                command.ExecuteNonQuery();
              }
              return true;
            });
          }
        } finally {
          if (activated != null)
            Marshal.ReleaseComObject(activated);
          if (device != null)
            Marshal.ReleaseComObject(device);
          if (enumerator != null)
            Marshal.ReleaseComObject(enumerator);
        }
      }
    }

    /// <summary>Rejects malformed durable snapshots before any audio device is accessed.</summary>
    private static JObject ParseSnapshot(string json) {
      var snapshot = JObject.Parse(json);
      var id = snapshot["EndpointId"];
      var volume = snapshot["Volume"];
      var muted = snapshot["Muted"];
      if (id?.Type != JTokenType.String || string.IsNullOrWhiteSpace(id.Value<string>()) ||
          id.Value<string>().IndexOf('\0') >= 0 || muted?.Type != JTokenType.Boolean ||
          (volume?.Type != JTokenType.Float && volume?.Type != JTokenType.Integer))
        throw new InvalidOperationException("Invalid persisted screen-off audio snapshot.");
      var scalar = volume.Value<double>();
      if (double.IsNaN(scalar) || double.IsInfinity(scalar) || scalar < 0 || scalar > 1)
        throw new InvalidOperationException("Invalid persisted screen-off audio volume.");
      return snapshot;
    }

    // Declare native methods in vtable order, up to the final method used.
    // HRESULT failures are translated to exceptions by COM interop.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator {
      /// <summary>Enumerates matching native endpoints.</summary>
      void EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
      /// <summary>Gets the default native endpoint for a flow and role.</summary>
      void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
      /// <summary>Gets the original native endpoint by its persistent identifier.</summary>
      void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice {
      /// <summary>Activates an interface on this endpoint.</summary>
      void Activate(ref Guid interfaceId, uint classContext, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object instance);
      /// <summary>Opens the endpoint property store.</summary>
      void OpenPropertyStore(uint access, out IntPtr properties);
      /// <summary>Gets the endpoint's persistent identifier.</summary>
      void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume {
      /// <summary>Registers a native volume notification callback.</summary>
      void RegisterControlChangeNotify(IntPtr callback);
      /// <summary>Unregisters a native volume notification callback.</summary>
      void UnregisterControlChangeNotify(IntPtr callback);
      /// <summary>Gets the number of audio channels.</summary>
      void GetChannelCount(out uint count);
      /// <summary>Sets master volume in decibels.</summary>
      void SetMasterVolumeLevel(float level, ref Guid context);
      /// <summary>Sets normalized master volume.</summary>
      void SetMasterVolumeLevelScalar(float level, ref Guid context);
      /// <summary>Gets master volume in decibels.</summary>
      void GetMasterVolumeLevel(out float level);
      /// <summary>Gets normalized master volume.</summary>
      void GetMasterVolumeLevelScalar(out float level);
      /// <summary>Sets channel volume in decibels.</summary>
      void SetChannelVolumeLevel(uint channel, float level, ref Guid context);
      /// <summary>Sets normalized channel volume.</summary>
      void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
      /// <summary>Gets channel volume in decibels.</summary>
      void GetChannelVolumeLevel(uint channel, out float level);
      /// <summary>Gets normalized channel volume.</summary>
      void GetChannelVolumeLevelScalar(uint channel, out float level);
      /// <summary>Sets the endpoint mute state.</summary>
      void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
      /// <summary>Gets the endpoint mute state.</summary>
      void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
  }
}
