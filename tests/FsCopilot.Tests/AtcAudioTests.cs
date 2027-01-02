namespace FsCopilot.Tests;

using FsCopilot.Audio;
using Xunit;

public class AtcAudioTests
{
    [Theory]
    [InlineData(0xA3, -1, true, true)]      // the same key as push-to-talk, held for the other pilot
    [InlineData(0xA3, -1, false, false)]    // nobody else talks: this pilot's hand
    [InlineData(0x20, -1, true, false)]     // another key
    [InlineData(0xA3, 0, true, false)]      // a joystick button
    public void The_key_held_for_the_other_pilot_is_not_this_pilots(int key, int joy, bool held, bool byUs) =>
        Assert.Equal(byUs, AtcVoice.PressedByUs(new(key, joy, 3), 0xA3, held));

    [Theory]
    [InlineData(.05f, .05f, true)]
    [InlineData(.6f, .05f, false)]    // moved in the Windows mixer since
    [InlineData(.05f, -1f, false)]
    public void Only_a_level_set_here_is_put_back(float now, float set, bool back) => Assert.Equal(back, AtcHost.StillOurs(now, set));
}
