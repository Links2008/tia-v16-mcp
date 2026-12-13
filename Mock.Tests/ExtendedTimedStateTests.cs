using System;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class ExtendedTimedStateTests
{
    [Fact] public void TofDelaysOnlyFallingEdgesAndHighCancelsPendingDelay()
    {
        var t=new MockTimedState("TOF",100);t.Step(0,false);Assert.False(t.Q);t.Step(10,true);Assert.True(t.Q);
        t.Step(20,false);t.Step(119,false);Assert.True(t.Q);Assert.Equal(99,t.ElapsedMs);t.Step(120,false);Assert.False(t.Q);Assert.Equal(100,t.ElapsedMs);
        t.Step(200,false);Assert.Equal(100,t.ElapsedMs);t.Step(200,true);Assert.True(t.Q);Assert.Equal(0,t.ElapsedMs);
        t.Step(210,false);t.Step(250,true);Assert.True(t.Q);Assert.Equal(0,t.ElapsedMs);t.Step(500,false);t.Step(599,false);Assert.True(t.Q);t.Step(600,false);Assert.False(t.Q);
    }
    [Fact] public void TpIgnoresEdgesDuringPulseAndDoesNotQueueThem()
    {
        var t=new MockTimedState("TP",100);t.Step(0,true);Assert.True(t.Q);t.Step(20,false);Assert.True(t.Q);
        t.Step(70,true);Assert.Equal(70,t.ElapsedMs);t.Step(99,true);Assert.True(t.Q);t.Step(100,true);Assert.False(t.Q);Assert.Equal(100,t.ElapsedMs);
        t.Step(200,true);Assert.False(t.Q);t.Step(200,false);Assert.Equal(0,t.ElapsedMs);t.Step(200,true);Assert.True(t.Q);Assert.Equal(0,t.ElapsedMs);
        t.Step(300,false);Assert.False(t.Q);Assert.Equal(0,t.ElapsedMs);
    }
    [Fact] public void TpCanStartOnANewEdgeAtTheOldDeadline()
    {
        var t=new MockTimedState("TP",100);t.Step(0,true);t.Step(50,false);t.Step(100,true);Assert.True(t.Q);Assert.Equal(0,t.ElapsedMs);
        t.Step(200,true);Assert.False(t.Q);Assert.Equal(100,t.ElapsedMs);
    }
    [Fact] public void CtdLoadHasPriorityAndReleaseDoesNotCountHeldInput()
    {
        var c=new MockTimedState("CTD",2);c.Step(0,false);Assert.True(c.Q);
        c.Step(0,true,load:true);Assert.Equal(2,c.Count);Assert.False(c.Q);c.Step(0,true);Assert.Equal(2,c.Count);
        c.Step(0,false);c.Step(0,true);Assert.Equal(1,c.Count);c.Step(0,false);c.Step(0,true);Assert.Equal(0,c.Count);Assert.True(c.Q);
        c.Step(0,false);c.Step(0,true);Assert.Equal(-1,c.Count);c.Step(0,true,load:true);Assert.Equal(2,c.Count);
    }
    [Fact] public void CtudPrioritiesBothEdgesAndBothOutputsAreExplicit()
    {
        var c=new MockTimedState("CTUD",2);c.Step(0,false);Assert.False(c.Q);Assert.True(c.Qd);
        c.Step(0,true,down:true);Assert.Equal(0,c.Count);c.Step(0,false,down:false);c.Step(0,true);Assert.Equal(1,c.Count);
        c.Step(0,false);c.Step(0,true);Assert.True(c.Q);Assert.False(c.Qd);Assert.Equal(2,c.Count);
        c.Step(0,true,reset:true,load:true,down:true);Assert.Equal(0,c.Count);Assert.True(c.Qd);c.Step(0,true,load:true,down:true);Assert.Equal(2,c.Count);
        c.Step(0,true,down:true);Assert.Equal(2,c.Count);c.Step(0,true,down:false);c.Step(0,true,down:true);Assert.Equal(1,c.Count);
    }
    [Theory][InlineData("CTD")][InlineData("CTUD")]
    public void SignedCountersSaturateAtLowerBound(string kind)
    {
        var c=new MockTimedState(kind,2);
        for(int n=0;n<32772;n++){c.Step(n,false,down:false);c.Step(n,kind=="CTD",down:kind=="CTUD");}
        Assert.Equal(-32768,c.Count);Assert.True(kind=="CTD"?c.Q:c.Qd);
    }
    [Fact] public void CtudSimultaneousEdgesDoNotMoveEvenAtUpperSaturation()
    {
        var c=new MockTimedState("CTUD",32767);c.Step(0,false,load:true);c.Step(0,true);Assert.Equal(32767,c.Count);
        c.Step(0,false);c.Step(0,true,down:true);Assert.Equal(32767,c.Count);
    }
}
