using System;
using System.Collections.Generic;
using System.Reflection;
using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class DmrSlotChoiceTests
    {
        private static List<int> Play(int choice, params int[] slots)
        {
            var pipe = new NativeDvPipeline(_ => { }, (_, __, ___) => { }, _ => { }) { DmrSlotChoice = choice };
            var heard = new List<int>();
            pipe.DmrSlotHeard += heard.Add;
            var play = typeof(NativeDvPipeline).GetMethod("PlayDmr", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var slot in slots)
                play.Invoke(pipe, new object[] { new DmrVoiceBurst(0, 0, "BS voice", Array.Empty<byte[]>(), 1, false, 0) { Slot = slot } });
            return heard;
        }

        [Theory]
        [InlineData(1, new[] { 1 })]
        [InlineData(2, new[] { 2 })]
        public void A_chosen_slot_is_the_only_one_played(int choice, int[] expected) => Assert.Equal(expected, Play(choice, 2, 1, 2, 1));

        [Fact]
        public void The_other_slot_is_never_heard_when_one_is_chosen() => Assert.Equal(new[] { 2 }, Play(2, 1, 2, 1, 2, 1));

        [Fact]
        public void Direct_mode_is_played_whatever_the_choice() => Assert.Equal(new[] { 1 }, Play(2, 0));

        [Fact]
        public void An_out_of_range_choice_is_automatic() => Assert.Equal(0, new NativeDvPipeline(_ => { }, (_, __, ___) => { }, _ => { }) { DmrSlotChoice = 7 }.DmrSlotChoice);
    }
}
