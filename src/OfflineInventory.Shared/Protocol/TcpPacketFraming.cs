using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace OfflineInventory.Shared.Protocol;

/// <summary>
/// Custom TCP length-prefixed framing protocol:
/// [4-byte Big-Endian Int32 Payload Length][UTF-8 JSON Payload]
/// </summary>
public static class TcpPacketFraming
{
    public const int MaxPacketBytes = 16 * 1024 * 1024; // 16 MB safety cap

    public static async Task SendAsync(
        Stream stream,
        PacketEnvelope envelope,
        SemaphoreSlim writeLock,
        CancellationToken cancellationToken = default)
    {
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ProtocolJson.Options);
        if (payloadBytes.Length > MaxPacketBytes)
        {
            throw new InvalidOperationException($"Packet size {payloadBytes.Length} exceeds limit {MaxPacketBytes}.");
        }

        byte[] frame = new byte[4 + payloadBytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payloadBytes.Length);
        Buffer.BlockCopy(payloadBytes, 0, frame, 4, payloadBytes.Length);

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static async Task<PacketEnvelope?> ReceiveAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[4];
        bool hasHeader = await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (!hasHeader)
        {
            return null;
        }

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(header);
        if (payloadLength <= 0 || payloadLength > MaxPacketBytes)
        {
            throw new InvalidDataException($"Invalid TCP frame length: {payloadLength}.");
        }

        byte[] payloadBytes = new byte[payloadLength];
        bool hasPayload = await ReadExactAsync(stream, payloadBytes, cancellationToken).ConfigureAwait(false);
        if (!hasPayload)
        {
            return null;
        }

        PacketEnvelope? envelope = JsonSerializer.Deserialize<PacketEnvelope>(payloadBytes, ProtocolJson.Options);
        if (envelope == null)
        {
            throw new InvalidDataException("Received null packet envelope.");
        }

        return envelope;
    }

    private static async Task<bool> ReadExactAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int bytesRead = await stream.ReadAsync(
                buffer.AsMemory(offset, buffer.Length - offset),
                cancellationToken).ConfigureAwait(false);

            if (bytesRead == 0)
            {
                return false; // Clean remote disconnect
            }

            offset += bytesRead;
        }

        return true;
    }
}
