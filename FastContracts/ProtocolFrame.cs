using System;
using System.IO;

namespace FastContracts
{
    public enum ProtocolOperation : ushort
    {
        Ping = 1,
        Search = 2,
        HotkeyDecision = 3,
        WindowLayout = 4,
        Ocr = 5,
        ImageRecognition = 6,
        CommandConditions = 7,
        Pinyin = 8,
        CommandModel = 9,
        Markdown = 10,
        CommandCatalog = 11,
        ExecutionPreparation = 12,
        TemplateSelection = 13,
        InputPositions = 14,
        InputSteps = 15,
        ScriptGroups = 16,
        ProtectedData = 17,
        LicenseAuthorization = 18,
        LicenseSession = 19,
        ScriptAuthorization = 20,
        VisionAdmission = 21,
        LicenseUsageInspection = 22,
        InspectAnonymousMeter = 23
    }

    public enum ProtocolKind : byte { Request = 1, Response = 2, Error = 3, Diagnostic = 4 }

    public enum ProtocolLane { Ordinary, Layout, Markdown, Ocr, Image, CatalogBuild, Input }

    /// <summary>A versioned, bounded binary message on the private Core pipe.</summary>
    public sealed class ProtocolFrame
    {
        public const byte Version = 28;
        public const int LaneCount = 7;
        public const int ImageConcurrency = 4;
        public const int RequestCapacity = LaneCount + ImageConcurrency - 1;

        /// <summary>Bounds image workers independently while retaining single admission for other lanes.</summary>
        public static int GetLaneCapacity(ProtocolLane lane)
        {
            return lane == ProtocolLane.Image ? ImageConcurrency : 1;
        }
        public const int MaxPayload = 32 * 1024 * 1024;
        private const int HeaderSize = 12;

        public ProtocolKind Kind { get; private set; }
        public ProtocolOperation Operation { get; private set; }
        public long RequestId { get; private set; }
        public byte[] Payload { get; private set; }

        /// <summary>Separates independent work while retaining catalog and licensing mutation order.</summary>
        public static ProtocolLane GetLane(ProtocolOperation operation, byte[] payload)
        {
            switch (operation)
            {
                case ProtocolOperation.WindowLayout: return ProtocolLane.Layout;
                case ProtocolOperation.Markdown: return ProtocolLane.Markdown;
                case ProtocolOperation.Ocr: return ProtocolLane.Ocr;
                case ProtocolOperation.ImageRecognition: return ProtocolLane.Image;
                case ProtocolOperation.CommandCatalog:
                    var request = ContractJson.Decode<CommandCatalogRequest>(payload);
                    return request?.Operation == "prepare" || request?.Operation == "warm"
                        ? ProtocolLane.CatalogBuild : ProtocolLane.Ordinary;
                case ProtocolOperation.HotkeyDecision:
                    var hotkey = ContractJson.Decode<HotkeyRequest>(payload);
                    return hotkey != null && hotkey.Trigger < 0 ? ProtocolLane.Input : ProtocolLane.Ordinary;
                case ProtocolOperation.CommandConditions:
                case ProtocolOperation.ExecutionPreparation:
                case ProtocolOperation.TemplateSelection:
                case ProtocolOperation.InputPositions:
                case ProtocolOperation.InputSteps:
                    return ProtocolLane.Input;
                default: return ProtocolLane.Ordinary;
            }
        }

        /// <summary>Builds a frame after checking the public operation allowlist.</summary>
        public ProtocolFrame(ProtocolKind kind, ProtocolOperation operation, long requestId, byte[] payload)
        {
            if (kind < ProtocolKind.Request || kind > ProtocolKind.Diagnostic || !Allowed(operation) || requestId <= 0)
                throw new InvalidDataException("Invalid protocol header");
            if (payload == null || payload.Length > MaxPayload)
                throw new InvalidDataException("Invalid protocol payload size");
            Kind = kind;
            Operation = operation;
            RequestId = requestId;
            Payload = payload;
        }

        /// <summary>Rejects operations outside the explicit contract.</summary>
        public static bool Allowed(ProtocolOperation operation)
        {
            return operation == ProtocolOperation.Ping || operation == ProtocolOperation.Search ||
                operation == ProtocolOperation.HotkeyDecision || operation == ProtocolOperation.WindowLayout ||
                operation == ProtocolOperation.Ocr || operation == ProtocolOperation.ImageRecognition ||
                operation == ProtocolOperation.CommandConditions || operation == ProtocolOperation.Pinyin ||
                operation == ProtocolOperation.CommandModel || operation == ProtocolOperation.Markdown ||
                operation == ProtocolOperation.CommandCatalog || operation == ProtocolOperation.ExecutionPreparation ||
                operation == ProtocolOperation.TemplateSelection || operation == ProtocolOperation.InputPositions ||
                operation == ProtocolOperation.InputSteps || operation == ProtocolOperation.ScriptGroups ||
                operation == ProtocolOperation.ProtectedData || operation == ProtocolOperation.LicenseAuthorization ||
                operation == ProtocolOperation.LicenseSession || operation == ProtocolOperation.ScriptAuthorization ||
                operation == ProtocolOperation.VisionAdmission || operation == ProtocolOperation.LicenseUsageInspection ||
                operation == ProtocolOperation.InspectAnonymousMeter;
        }

        /// <summary>Writes one complete bounded frame.</summary>
        public void Write(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException("stream");
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                writer.Write(HeaderSize + Payload.Length);
                writer.Write(Version);
                writer.Write((byte)Kind);
                writer.Write((ushort)Operation);
                writer.Write(RequestId);
                writer.Write(Payload);
                writer.Flush();
            }
        }

        /// <summary>Reads exactly one frame, rejecting malformed length and version before allocation.</summary>
        public static ProtocolFrame Read(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException("stream");
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true))
            {
                int size = reader.ReadInt32();
                if (size < HeaderSize || size > HeaderSize + MaxPayload)
                    throw new InvalidDataException("Invalid frame length");
                byte version = reader.ReadByte();
                if (version != Version) throw new InvalidDataException("Unsupported protocol version");
                var kind = (ProtocolKind)reader.ReadByte();
                var operation = (ProtocolOperation)reader.ReadUInt16();
                long id = reader.ReadInt64();
                var payload = reader.ReadBytes(size - HeaderSize);
                if (payload.Length != size - HeaderSize) throw new EndOfStreamException();
                return new ProtocolFrame(kind, operation, id, payload);
            }
        }
    }
}
