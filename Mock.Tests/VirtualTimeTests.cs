using System;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class VirtualTimeTests
{
    [Fact] public void TonBoundaryDropAndRestartUseVirtualTime()
    {
        var timer=new MockTimedState("TON",100);timer.Step(0,true);Assert.False(timer.Q);
        timer.Step(99,true);Assert.Equal(99,timer.ElapsedMs);Assert.False(timer.Q);
        timer.Step(100,true);Assert.True(timer.Q);Assert.Equal(100,timer.ElapsedMs);
        timer.Step(500,true);Assert.Equal(100,timer.ElapsedMs);
        timer.Step(500,false);Assert.False(timer.Q);Assert.Equal(0,timer.ElapsedMs);
        timer.Step(1000,true);Assert.False(timer.Q);timer.Step(1100,true);Assert.True(timer.Q);
    }
    [Fact] public void TonInterruptedDelayDoesNotAccumulate()
    {
        var timer=new MockTimedState("TON",100);timer.Step(0,true);timer.Step(80,false);timer.Step(90,true);
        timer.Step(180,true);Assert.False(timer.Q);timer.Step(190,true);Assert.True(timer.Q);
    }
    [Fact] public void CtuCountsEdgesNotHeldLevelsAndResetHasPriority()
    {
        var counter=new MockTimedState("CTU",2);counter.Step(0,true);counter.Step(100,true);Assert.Equal(1,counter.Count);
        counter.Step(100,false);counter.Step(100,true);Assert.True(counter.Q);Assert.Equal(2,counter.Count);
        counter.Step(200,false);counter.Step(200,true,true);Assert.Equal(0,counter.Count);Assert.False(counter.Q);
        counter.Step(300,true);Assert.Equal(0,counter.Count);counter.Step(300,false);counter.Step(300,true);Assert.Equal(1,counter.Count);
    }
    [Fact] public void CounterSaturatesAndInstancesAreIndependent()
    {
        var a=new MockTimedState("CTU",32767);var b=new MockTimedState("CTU",2);
        for(int n=0;n<32770;n++){a.Step(n,false);a.Step(n,true);}
        Assert.Equal(32767,a.Count);Assert.True(a.Q);Assert.Equal(0,b.Count);
    }
    [Fact] public void BackwardsTimeAndUnsupportedPresetsAreRejected()
    {
        var timer=new MockTimedState("TON",100);timer.Step(100,true);Assert.Throws<ArgumentException>(()=>timer.Step(99,true));
        Assert.Throws<ArgumentException>(()=>new MockTimedState("TON",0));Assert.Throws<ArgumentException>(()=>new MockTimedState("CTU",32768));
        Assert.Throws<ArgumentException>(()=>new MockTimedState("TONR",100));
    }
}
