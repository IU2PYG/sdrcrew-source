using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class X2TdmaNativeTests
{
    // link control bit of each bit of the sync field in the signalling bursts 1, 2 and 4
    private static readonly Dictionary<int, int[]> Tables = new()
    {
        [1] = new[] { 8,0, 9,11, 10,22, 11,32, 12,42, 13,52, 14,62, 16,1, 17,12, 18,23, 19,33, 20,43, 21,53, 22,63, 24,2, 25,13, 26,24, 27,34, 28,44, 29,54, 30,64, 32,3, 33,14, 34,25, 35,35, 36,45, 37,55, 38,65 },
        [2] = new[] { 8,4, 9,15, 10,26, 11,36, 12,46, 13,56, 14,66, 16,5, 17,16, 18,27, 19,37, 20,47, 21,57, 22,67, 24,6, 25,17, 26,28, 27,38, 28,48, 29,58, 30,68, 32,7, 33,18, 34,29, 35,39, 36,49, 37,59, 38,69 },
        [4] = new[] { 8,8, 9,19, 10,30, 11,40, 12,50, 13,60, 14,70, 16,9, 17,20, 18,31, 19,41, 20,51, 21,61, 22,71, 24,10, 25,21 },
    };

    private static float Level(int high, int low) => (high, low) switch { (0, 0) => 1, (0, 1) => 3, (1, 0) => -1, _ => -3 };

    private static List<float> Signal(int group, int source, int superframes, bool inverted)
    {
        var random = new Random(5);
        var link = new byte[72];
        void Put(int at, int count, int value) { for (var i = 0; i < count; i++) link[at + i] = (byte)((value >> (count - 1 - i)) & 1); }
        Put(32, 16, group); Put(48, 24, source);
        var levels = new List<float>();
        float Any() => new[] { 3f, 1f, -1f, -3f }[random.Next(4)];
        for (var i = 0; i < 200; i++) levels.Add(Any());
        for (var frame = 0; frame < superframes; frame++)
            for (var burst = 0; burst < 6; burst++)
            {
                for (var i = 0; i < 54; i++) levels.Add(Any());
                if (burst == 0) foreach (var c in "113131333331313331113311") levels.Add(c == '1' ? 3 : -3);
                else
                {
                    var field = new byte[48];
                    if (Tables.TryGetValue(burst, out var t)) for (var i = 0; i < t.Length; i += 2) field[t[i]] = link[t[i + 1]];
                    for (var i = 0; i < 24; i++) levels.Add(Level(field[2 * i], field[2 * i + 1]));
                }
                for (var i = 0; i < 54; i++) levels.Add(Any());
                for (var i = 0; i < 156; i++) levels.Add(Any());
            }
        if (inverted) for (var i = 0; i < levels.Count; i++) levels[i] = -levels[i];
        return levels;
    }

    [Fact]
    public void Reports_the_call_and_plays_the_voice()
    {
        var rx = new X2TdmaReceiver(); var calls = new List<X2Call>(); var audio = 0;
        rx.CallReceived += calls.Add; rx.VoiceReceived += _ => audio++;
        rx.Process(Signal(765, 4321, 4, false));
        Assert.Equal(new X2Call(false, 765, 4321, false), Assert.Single(calls));
        Assert.Equal(3, rx.Frames);
        Assert.Equal(3 * 6 * 3, audio);
    }

    [Fact]
    public void Upside_down_it_is_data_and_stays_silent()
    {
        var rx = new X2TdmaReceiver(); var events = 0;
        rx.CallReceived += _ => events++; rx.VoiceReceived += _ => events++;
        rx.Process(Signal(765, 4321, 4, true));
        Assert.Equal(0, events);
    }

    [Fact]
    public void One_superframe_alone_is_no_call()
    {
        var rx = new X2TdmaReceiver(); var events = 0;
        rx.CallReceived += _ => events++; rx.VoiceReceived += _ => events++;
        rx.Process(Signal(1, 2, 1, false));
        Assert.Equal(0, events);
    }
}
