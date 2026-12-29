using System.Buffers.Binary;

internal static class LabProtocol
{
    internal const int FrameSize = 43;
    internal const int BatchSize = 4096;
    private static readonly string[] ErrorKeys =
        ["parse_errors", "rx_drops", "uart_errors", "tx_rejected", "injected_drop", "injected_dup", "injected_crc"];

    internal static void CheckFrames(byte[] buffer, int offset, int count)
    {
        for (int seq = 1; seq <= count; seq++, offset += FrameSize)
        {
            var frame = buffer.AsSpan(offset, FrameSize);
            if (frame[0] != 0xA5 || frame[1] != 0x5A || frame[2] != 0x90 ||
                BinaryPrimitives.ReadUInt32LittleEndian(frame[3..]) != seq ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame[7..]) != 32)
                throw new InvalidDataException($"Expected HEX frame {seq} at batch offset {offset}.");
            if (SerialLabWire.Crc16(buffer, offset + 2, 39) != BinaryPrimitives.ReadUInt16LittleEndian(frame[41..]))
                throw new InvalidDataException($"CRC error in frame {seq}.");
            for (int i = 0; i < 32; i++)
                if (frame[9 + i] != (byte)(seq + i))
                    throw new InvalidDataException($"Wrong payload in frame {seq}, byte {i}.");
        }
    }

    internal static Dictionary<string, uint> CheckStatus(string line, Dictionary<string, uint>? prior, int frames,
        uint commands = 3)
    {
        if (!line.StartsWith("STATUS ", StringComparison.Ordinal)) throw new InvalidDataException(line);
        var fields = line[7..].Split(' ').Select(x => x.Split('=')).ToDictionary(x => x[0], x => uint.Parse(x[1]));
        if (fields.Count != 11 || fields["baud"] != 115200 || !fields.ContainsKey("tick") ||
            !fields.ContainsKey("records") || !fields.ContainsKey("commands"))
            throw new InvalidDataException($"Invalid board status: {line}");
        foreach (string key in ErrorKeys)
            if (fields[key] != (prior?[key] ?? 0))
                throw new InvalidDataException($"Board {key} changed: {line}");
        // A regular batch has one HEX command, a binary echo and the status query itself.
        if (prior != null && (unchecked(fields["records"] - prior["records"]) != frames ||
            unchecked(fields["commands"] - prior["commands"]) != commands))
            throw new InvalidDataException($"Board counters do not match the host: {line}");
        return fields;
    }

    internal static void SelfTest()
    {
        byte[] Frame(uint seq, bool bad = false)
        {
            var payload = Enumerable.Range(0, 32).Select(i => (byte)(seq + i)).ToArray();
            if (bad) payload[7] ^= 1;
            return SerialLabWire.Encode(0x90, seq, payload);
        }

        static void Reject(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted invalid evidence.");
        }

        byte[] bytes = [0, .. Frame(1), .. Frame(2)];
        CheckFrames(bytes, 1, 2);
        bytes[^1] ^= 1;
        Reject(() => CheckFrames(bytes, 1, 2));
        Reject(() => CheckFrames([.. Frame(1), .. Frame(1)], 0, 2));
        Reject(() => CheckFrames(Frame(2), 0, 1));
        Reject(() => CheckFrames(Frame(1, true), 0, 1));
        const string status = "STATUS tick=1 baud=115200 commands=8 parse_errors=0 rx_drops=0 uart_errors=0 tx_rejected=0 records=10 injected_drop=0 injected_dup=0 injected_crc=0";
        var first = CheckStatus(status, null, 0);
        var next = status.Replace("commands=8", "commands=11").Replace("records=10", "records=12");
        CheckStatus(next, first, 2);
        Reject(() => CheckStatus(next, first, 1));
        Reject(() => CheckStatus(next.Replace("rx_drops=0", "rx_drops=1"), first, 2));
        Reject(() => CheckStatus(status, first, 0));
        Console.WriteLine("PASS frame, CRC, payload, sequence and board counter checks.");
    }
}
