using VirtualWheelClient;

namespace ProtocolTests;

/// <summary>
/// Hardware-free checks for the iBus parser, G920 axis mapping and the
/// G920 HID report/control-report layouts (10-byte input report with Report
/// ID 0x01, 20-byte vendor control report with Report ID 0x11).
/// Run with: dotnet run --project tests\ProtocolTests -c Release
/// </summary>
internal static class Program
{
    private static int _failures;

    private static int Main()
    {
        TestIbusSingleFrameSplitReads();
        TestIbusGarbageAndBackToBackFrames();
        TestIbusChecksumFailureResyncs();
        TestIbusTruncatedFrameResyncs();
        TestWheelReportLayout();
        TestControlReportLayout();
        TestNeutralState();
        TestSteeringMapping();
        TestPedalMapping();
        TestButtonMapping();
        TestConfigurableButtonBindings();
        TestAllG920Buttons();
        TestButtonBindingNormalization();
        TestFailsafeWindow();

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} TEST(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void TestIbusSingleFrameSplitReads()
    {
        ushort[] channels = { 32767, 1500, 2500, 33183, 33184, 32415, 32479, 0, 0 };
        byte[] frame = BuildFrame(channels);
        var reader = new IbusReader();

        int frames = 0;
        foreach (byte b in frame)
        {
            frames += reader.Feed(new[] { b });
        }

        Check(frames == 1, "split read: one frame parsed");
        Check(reader.ValidFrames == 1, "split read: ValidFrames == 1");
        Check(reader.BadBytes == 0, "split read: no bad bytes");
        CheckChannels(reader, channels, "split read");
    }

    private static void TestIbusGarbageAndBackToBackFrames()
    {
        ushort[] first = { 1000, 1, 2, 3, 4, 5, 6, 7, 8 };
        ushort[] second = { 65000, 9, 10, 11, 12, 13, 14, 15, 16 };
        var reader = new IbusReader();

        var stream = new List<byte>();
        stream.AddRange(new byte[] { 0x00, 0x16, 0x99, 0xAA }); // includes a false 0x16 0x99 pair
        stream.AddRange(BuildFrame(first));
        stream.AddRange(BuildFrame(second));

        int frames = reader.Feed(stream.ToArray());

        Check(frames == 2, "garbage + 2 frames: two frames parsed");
        Check(reader.ValidFrames == 2, "garbage + 2 frames: ValidFrames == 2");
        Check(reader.BadBytes == 4, $"garbage + 2 frames: 4 bad bytes (got {reader.BadBytes})");
        CheckChannels(reader, second, "garbage + 2 frames: newest frame");
    }

    private static void TestIbusChecksumFailureResyncs()
    {
        ushort[] badChannels = { 1111, 2222, 3333, 4444, 5555, 6666, 7777, 8888, 9999 };
        ushort[] goodChannels = { 12000, 13000, 14000, 15000, 16000, 17000, 18000, 19000, 20000 };

        byte[] bad = BuildFrame(badChannels);
        bad[5] ^= 0x01; // corrupt the payload; checksum no longer matches

        byte[] good = BuildFrame(goodChannels);

        var reader = new IbusReader();
        reader.Feed(bad);
        Check(reader.ValidFrames == 0, "corrupt frame: rejected");
        Check(reader.BadBytes > 0, "corrupt frame: bad bytes counted");

        byte[] corruptThenGood = new byte[bad.Length + good.Length];
        Buffer.BlockCopy(bad, 0, corruptThenGood, 0, bad.Length);
        Buffer.BlockCopy(good, 0, corruptThenGood, bad.Length, good.Length);

        var reader2 = new IbusReader();
        int frames = reader2.Feed(corruptThenGood);
        Check(frames == 1, "corrupt + good: only the good frame parsed");
        Check(reader2.ValidFrames == 1, "corrupt + good: ValidFrames == 1");
        CheckChannels(reader2, goodChannels, "corrupt + good");
    }

    private static void TestIbusTruncatedFrameResyncs()
    {
        ushort[] truncatedChannels = { 40000, 40001, 40002, 40003, 40004, 40005, 40006, 40007, 40008 };
        ushort[] fullChannels = { 32767, 10, 20, 30, 40, 50, 60, 70, 80 };

        byte[] truncated = BuildFrame(truncatedChannels);
        byte[] full = BuildFrame(fullChannels);

        var reader = new IbusReader();
        reader.Feed(truncated.AsSpan(0, 10)); // board reset or dropped bytes mid-frame
        int frames = reader.Feed(full);

        Check(frames == 1, "truncated + full: resynchronised on the full frame");
        CheckChannels(reader, fullChannels, "truncated + full");
    }

    private static void TestWheelReportLayout()
    {
        // bits 0, 5 and 18 -> downshift (left paddle, bit 5) plus two more.
        uint buttons = 0x00040021;
        var state = new WheelState(
            Steering: 0x1234,
            Throttle: 65535,
            Brake: 0,
            Clutch: 32768,
            Buttons: buttons);

        // packed = hat (0x0F) | (buttons << 4) = 0x0F | 0x00400210 = 0x0040021F
        byte[] expectedPayload =
        {
            0x1F, 0x02, 0x40,       // 0..2  packed hat + 19 buttons, little-endian
            0x34, 0x12,             // 3..4  X steering, little-endian
            0x00,                   // 5     Y accelerator: 65535 pressed -> raw 0x00
            0xFF,                   // 6     Z brake: 0 released -> raw 0xFF
            0x7F,                   // 7     Rz clutch: 32768 pressed -> raw 0x7F
            0x07                    // 8     vendor bits
        };

        byte[] payload = new byte[WheelProtocol.StatePayloadLength];
        WheelReport.BuildStatePayload(payload, state);
        Check(payload.SequenceEqual(expectedPayload), "9-byte state payload matches the G920 input report layout");

        byte[] input = WheelReport.BuildInputReport(state);
        Check(input.Length == 10, "input report is 10 bytes (Report ID + 9-byte payload)");
        Check(input[0] == 0x01, "input report starts with Report ID 0x01");
        Check(input.AsSpan(1).SequenceEqual(expectedPayload), "input report bytes 1..9 are the packed state");

        // Highest button (19 -> bit 18) and lowest button (1 -> bit 0).
        byte[] highPayload = new byte[WheelProtocol.StatePayloadLength];
        WheelReport.BuildStatePayload(highPayload, WheelState.Neutral with { Buttons = 0x00040001 });
        uint packed = (uint)(highPayload[0] | (highPayload[1] << 8) | (highPayload[2] << 16));
        Check(packed == 0x0040001F, $"button mask packs above the hat nibble (got 0x{packed:X8})");

        // Out-of-range button bits are masked off.
        WheelReport.BuildStatePayload(highPayload, WheelState.Neutral with { Buttons = 0xFFF00000 });
        Check(highPayload[0] == 0x0F && highPayload[1] == 0 && highPayload[2] == 0,
            "button bits above 19 are masked off");
    }

    private static void TestControlReportLayout()
    {
        var state = new WheelState(
            Steering: 0x1234,
            Throttle: 65535,
            Brake: 0,
            Clutch: 32768,
            Buttons: 0x00040021);

        byte[] statePayload = new byte[WheelProtocol.StatePayloadLength];
        WheelReport.BuildStatePayload(statePayload, state);

        byte[] report = WheelReport.BuildControlReport(state);
        Check(report.Length == WheelProtocol.ControlReportLength, "control report is 20 bytes");
        Check(report.Length == WheelReport.Length, "WheelReport.Length matches the control report length");
        Check(report[0] == WheelProtocol.ControlReportId && report[0] == 0x11, "control report starts with vendor Report ID 0x11");

        ReadOnlySpan<byte> magic = report.AsSpan(1, 4);
        Check(magic.SequenceEqual(WheelProtocol.ControlMagic), "control report magic is 'VWG9'");
        Check(report[5] == WheelProtocol.ControlVersion, "control report version is 0x01");
        Check(report.AsSpan(6, 9).SequenceEqual(statePayload), "control report bytes 6..14 carry the 9-byte state");

        bool reservedZero = true;
        for (int i = 15; i < 20; i++)
        {
            if (report[i] != 0)
            {
                reservedZero = false;
            }
        }

        Check(reservedZero, "control report reserved bytes 15..19 are zero");
    }

    private static void TestNeutralState()
    {
        byte[] payload = new byte[WheelProtocol.StatePayloadLength];
        WheelReport.BuildStatePayload(payload, WheelState.Neutral);

        byte[] expected =
        {
            0x0F, 0x00, 0x00,       // hat null, no buttons
            0xFF, 0x7F,             // steering 32767
            0xFF, 0xFF, 0xFF,       // throttle, brake and clutch released
            0x07                    // vendor bits
        };

        Check(payload.SequenceEqual(expected), "neutral state encodes hat 0x0F, X 32767, pedals 0xFF and vendor 0x07");

        byte[] input = WheelReport.BuildInputReport(WheelState.Neutral);
        Check(input[0] == 0x01 && input.AsSpan(1).SequenceEqual(expected),
            "neutral input report is 01 0F 00 00 FF 7F FF FF FF 07");
    }

    private static void TestSteeringMapping()
    {
        Check(SteeringMath.RawToAxis(1000, false) == 1000, "non-inverted mapping passes raw value through");
        Check(SteeringMath.RawToAxis(1000, true) == 64535, "inverted mapping mirrors around 65535");
        Check(SteeringMath.RawToAxis(32768, false) == 32768, "centre raw stays centre when not inverted");
        Check(SteeringMath.RawToAxis(32768, true) == 32767, "centre raw stays centre when inverted");
        Check(SteeringMath.RawToAxis(0, false) == 0, "raw minimum maps to 0");
        Check(SteeringMath.RawToAxis(65535, false) == 65535, "raw maximum maps to 65535");
        Check(SteeringMath.RawToSteering(1000, true) == 64535, "RawToSteering still inverts");
    }

    private static void TestPedalMapping()
    {
        Check(SteeringMath.AxisToG920Pedal(0) == 0xFF, "logical pedal 0 (released) maps to raw 0xFF");
        Check(SteeringMath.AxisToG920Pedal(65535) == 0x00, "logical pedal 65535 (pressed) maps to raw 0x00");
        Check(SteeringMath.AxisToG920Pedal(32768) == 0x7F, "logical pedal 32768 maps to raw 0x7F");
        Check(SteeringMath.AxisToG920Pedal(32767) == 0x80, "logical pedal 32767 maps to raw 0x80");
        Check(SteeringMath.AxisToG920Pedal(0x4000) == 0xBF, "logical pedal 0x4000 maps to raw 0xBF");
        Check(SteeringMath.AxisToG920Pedal(0xC000) == 0x40, "logical pedal 0xC000 maps to raw 0x40");

        bool monotonic = true;
        int previous = 256;
        for (int raw = 0; raw <= 65535; raw += 257)
        {
            int inverted = SteeringMath.AxisToG920Pedal((ushort)raw);
            if (inverted > previous)
            {
                monotonic = false;
            }

            previous = inverted;
        }

        Check(monotonic, "G920 pedal byte decreases monotonically as the logical pedal is pressed");
    }

    private static void TestButtonMapping()
    {
        ushort[] channels =
        {
            32768,  // CH1 steering
            0,      // CH2 accelerator released
            65535,  // CH3 brake fully pressed
            12345,  // CH4 unused by the G920 profile
            23456,  // CH5 unused
            34567,  // CH6 unused
            45678,  // CH7 unused
            65535,  // CH8 downshift pressed
            0       // CH9 upshift released
        };

        Check(SteeringMath.RawToButtons(channels) == 0x20, "CH8 downshift maps to G920 button 6 (left paddle, bit 5)");

        channels[7] = 0;
        channels[8] = 65535;
        Check(SteeringMath.RawToButtons(channels) == 0x10, "CH9 upshift maps to G920 button 5 (right paddle, bit 4)");

        channels[7] = 65535;
        Check(SteeringMath.RawToButtons(channels) == 0x30, "CH8+CH9 map to buttons 6+5 (bits 5+4)");

        channels[7] = 0;
        channels[8] = 0;
        Check(SteeringMath.RawToButtons(channels) == 0, "released shift channels give no buttons");

        channels[7] = 0x7FFF;
        channels[8] = 0x7FFF;
        Check(SteeringMath.RawToButtons(channels) == 0, "shift values below 0x8000 are not pressed");

        channels[7] = 0x8000;
        channels[8] = 0x8000;
        Check(SteeringMath.RawToButtons(channels) == 0x30, "shift values at 0x8000 are pressed");

        // Unused CH4..CH7 never produce a button with the default bindings.
        channels[3] = 0xFFFF;
        channels[4] = 0xFFFF;
        channels[5] = 0xFFFF;
        channels[6] = 0xFFFF;
        channels[7] = 0;
        channels[8] = 0;
        Check(SteeringMath.RawToButtons(channels) == 0, "CH4..CH7 do not map to G920 buttons by default");

        var defaults = ButtonBinding.CreateDefaults();
        Check(defaults.Count == 2, "defaults bind exactly the two shift paddles");
        Check(defaults.Any(b => b.Button == 6 && b.Channel == 7 && !b.Invert && b.Threshold == 32768),
            "default binding: button 6 (left paddle) <- CH8 (index 7)");
        Check(defaults.Any(b => b.Button == 5 && b.Channel == 8 && !b.Invert && b.Threshold == 32768),
            "default binding: button 5 (right paddle) <- CH9 (index 8)");
    }

    private static void TestConfigurableButtonBindings()
    {
        ushort[] channels =
        {
            0,      // CH1
            0,      // CH2
            0,      // CH3
            0xFFFF, // CH4
            0,      // CH5 (used active-low below)
            10000,  // CH6
            9999,   // CH7
            0,      // CH8
            32768   // CH9
        };

        var bindings = new List<ButtonBinding>
        {
            new() { Button = 1, Channel = 3 },
            new() { Button = 2, Channel = 4, Invert = true },
            new() { Button = 3, Channel = 5, Threshold = 10000 },
            new() { Button = 4, Channel = 6, Threshold = 10000 },
            new() { Button = 5, Channel = 7, Invert = true },
            new() { Button = 6, Channel = 3 },
            new() { Button = 7, Channel = 4, Invert = false },
            new() { Button = 8, Channel = 8, Threshold = 32769 },
            new() { Button = 19, Channel = 8, Threshold = 32768 }
        };

        uint mask = SteeringMath.RawToButtons(channels, bindings);
        Check(mask == 0x00040037,
            $"custom button bindings map any button with invert/threshold (got 0x{mask:X8})");
    }

    private static void TestAllG920Buttons()
    {
        ushort[] high = { 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF };
        var all = new List<ButtonBinding>();
        for (int button = 1; button <= WheelProtocol.ButtonCount; button++)
        {
            all.Add(new ButtonBinding { Button = button, Channel = (button - 1) % WheelProtocol.ChannelCount });
        }

        Check(SteeringMath.RawToButtons(high, all) == WheelProtocol.ButtonMask,
            "all 19 G920 buttons can be bound and pressed together");

        ushort[] single = new ushort[9];
        single[0] = 0x8000;
        var highest = new[] { new ButtonBinding { Button = 19, Channel = 0, Threshold = 0x8000 } };
        Check(SteeringMath.RawToButtons(single, highest) == 0x00040000,
            "G920 button 19 maps to bit 18 (DirectInput button 18)");

        Check(SteeringMath.RawToButtons(new ushort[9], all) == 0,
            "all low channels release all bound buttons");

        Check(SteeringMath.RawToButtons(high, Array.Empty<ButtonBinding>()) == 0,
            "no bindings leave every button released");
    }

    private static void TestButtonBindingNormalization()
    {
        var raw = new List<ButtonBinding>
        {
            new() { Button = 0, Channel = 1 },
            new() { Button = 20, Channel = 1 },
            new() { Button = 4, Channel = 9 },
            new() { Button = 4, Channel = -1 },
            new() { Button = 4, Channel = 3, Threshold = 0 },
            new() { Button = 4, Channel = 4 },
            new() { Button = 19, Channel = 8, Invert = true, Threshold = 70000 }
        };

        List<ButtonBinding> normalized = ButtonBinding.NormalizeList(raw);
        Check(normalized.Count == 2, "normalization drops invalid and duplicate bindings");
        Check(normalized[0].Button == 4 && normalized[0].Channel == 3 && normalized[0].Threshold == 1,
            "normalization keeps the first duplicate and clamps threshold low");
        Check(normalized[1].Button == 19 && normalized[1].Channel == 8 &&
              normalized[1].Invert && normalized[1].Threshold == 65535,
            "normalization sorts buttons and clamps threshold high");
        Check(ButtonBinding.NormalizeList(null).Count == 0, "normalizing null yields no bindings");
    }

    private static void TestFailsafeWindow()
    {
        Check(SteeringMath.IsStale(1000, 0, 500), "no frame yet is stale");
        Check(!SteeringMath.IsStale(1000, 900, 500), "recent frame is fresh");
        Check(!SteeringMath.IsStale(1400, 900, 500), "exactly at failsafe boundary is still fresh");
        Check(SteeringMath.IsStale(1401, 900, 500), "past failsafe boundary is stale");
    }

    private static byte[] BuildFrame(ushort[] channels)
    {
        if (channels.Length != IbusReader.ChannelCount)
        {
            throw new ArgumentException("Expected 9 channels.", nameof(channels));
        }

        var frame = new byte[IbusReader.FrameLength];
        frame[0] = IbusReader.HeaderLength;
        frame[1] = IbusReader.HeaderCommand;

        for (int i = 0; i < IbusReader.ChannelCount; i++)
        {
            frame[2 + (i * 2)] = (byte)(channels[i] & 0xFF);
            frame[3 + (i * 2)] = (byte)(channels[i] >> 8);
        }

        int sum = 0;
        for (int i = 0; i < 20; i++)
        {
            sum += frame[i];
        }

        int checksum = (0xFFFF - sum) & 0xFFFF;
        frame[20] = (byte)(checksum & 0xFF);
        frame[21] = (byte)(checksum >> 8);
        return frame;
    }

    private static void CheckChannels(IbusReader reader, ushort[] expected, string context)
    {
        ReadOnlySpan<ushort> actual = reader.LastChannels;
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                Fail($"{context}: channel {i + 1} expected {expected[i]}, got {actual[i]}");
                return;
            }
        }

        Pass($"{context}: all 9 channels match");
    }

    private static void Check(bool condition, string name)
    {
        if (condition)
        {
            Pass(name);
        }
        else
        {
            Fail(name);
        }
    }

    private static void Pass(string name)
    {
        Console.WriteLine("  PASS  " + name);
    }

    private static void Fail(string name)
    {
        _failures++;
        Console.WriteLine("  FAIL  " + name);
    }
}
