using System;
using System.Linq;
namespace SiemensMCPServer.Mock
{
    internal sealed class MockTimedState
    {
        internal bool Q,Qd; internal long ElapsedMs; internal int Count;
        private readonly string kind; private readonly int preset;
        private bool previous,previousDown,active; private long start,last=-1;
        internal static bool IsTimer(string kind)=>new[]{"TON","TOF","TP"}.Contains(kind);
        internal MockTimedState(string kind,int preset)
        {
            if(!new[]{"TON","TOF","TP","CTU","CTD","CTUD"}.Contains(kind)||preset<1||(!IsTimer(kind)&&preset>32767))throw new ArgumentException("仅支持固定正预设TIME定时和INT计数。");
            this.kind=kind;this.preset=preset;
            Q=kind=="CTD";Qd=kind=="CTUD";
        }
        internal void Step(long now,bool input,bool reset=false,bool load=false,bool down=false)
        {
            if(now<0||now<last)throw new ArgumentException("虚拟时间不能倒退。");last=now;
            if(kind=="TON")
            {
                if(input&&!previous)start=now;
                ElapsedMs=input?Math.Min(now-start,preset):0;Q=input&&ElapsedMs>=preset;
            }
            else if(kind=="TOF")
            {
                if(input){active=false;ElapsedMs=0;Q=true;}
                else
                {
                    if(previous){active=true;start=now;}
                    if(active){ElapsedMs=Math.Min(now-start,preset);if(ElapsedMs>=preset)active=false;}
                    Q=active;
                }
            }
            else if(kind=="TP")
            {
                if(active&&now-start>=preset){active=false;ElapsedMs=preset;}
                if(!active&&input&&!previous){active=true;start=now;}
                if(active)ElapsedMs=Math.Min(now-start,preset);else if(!input)ElapsedMs=0;
                Q=active;
            }
            else
            {
                bool up=kind!="CTD"&&input&&!previous,negative=kind=="CTD"?input&&!previous:kind=="CTUD"&&down&&!previousDown;
                if(kind!="CTD"&&reset)Count=0;
                else if(kind!="CTU"&&load)Count=preset;
                else if(up!=negative){if(up&&Count<32767)Count++;else if(negative&&Count>-32768)Count--;}
                Q=kind=="CTD"?Count<=0:Count>=preset;Qd=kind=="CTUD"&&Count<=0;
            }
            previous=input;previousDown=down;
        }
    }
}
