using System.Collections.Generic;
using System.Globalization;

namespace SiemensMCPServer.Mock
{
    // 这些是自写结构夹具，没有博途原生编译或设备验收记录。
    internal static class MockSamples
    {
        internal const string PlcBlocks = "p:BlockGroup/p:Blocks";
        internal const string PlcTags = "p:TagTableGroup/p:TagTables";
        internal const string PlcSources = "p:ExternalSourceGroup/p:ExternalSources";
        internal const string Screens = "p:ScreenFolder/p:Screens";
        internal const string HmiTags = "p:TagFolder/p:TagTables";
        internal const string Scl = "FUNCTION \"FC_Main\" : Void\n// 合成模拟源文件，不执行扫描逻辑。\nBEGIN\n    ;\nEND_FUNCTION\n";
        private static string Wrap(string body) => "<Document><Engineering version='V16'/><DocumentInfo><Comment>Synthetic mock fixture; native acceptance not run.</Comment></DocumentInfo>" + body + "</Document>";
        internal static string Lad => Wrap("<SW.Blocks.FC ID='0'><AttributeList><Name>Main_LAD</Name><Number>10</Number><HeaderAuthor>mock</HeaderAuthor><ProgrammingLanguage>LAD</ProgrammingLanguage><Interface><Sections/></Interface></AttributeList><ObjectList>" +
            "<SW.Blocks.CompileUnit ID='A' CompositionName='CompileUnits'><AttributeList><NetworkSource><FlgNet xmlns='http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4'><Parts>" +
            "<Access Scope='GlobalVariable' UId='21'><Symbol><Component Name='StartButton'/></Symbol></Access><Access Scope='GlobalVariable' UId='22'><Symbol><Component Name='MotorRun'/></Symbol></Access>" +
            "<Part Name='Contact' UId='23'/><Part Name='Coil' UId='24'/></Parts><Wires>" +
            "<Wire UId='25'><Powerrail/><NameCon UId='23' Name='in'/></Wire><Wire UId='26'><IdentCon UId='21'/><NameCon UId='23' Name='operand'/></Wire>" +
            "<Wire UId='27'><NameCon UId='23' Name='out'/><NameCon UId='24' Name='in'/></Wire><Wire UId='28'><IdentCon UId='22'/><NameCon UId='24' Name='operand'/></Wire>" +
            "</Wires></FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><MultilingualText ID='B' CompositionName='Title'><ObjectList><MultilingualTextItem ID='C'><AttributeList><Culture>zh-CN</Culture><Text>合成启停网络</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC>");
        internal static string TagTable => Wrap("<SW.Tags.PlcTagTable ID='0'><AttributeList><Name>DefaultTags</Name></AttributeList><ObjectList>" +
            Tag("1", "StartButton", "Bool", "%I0.0") + Tag("2", "StopButton", "Bool", "%I0.1") + Tag("3", "MotorRun", "Bool", "%Q0.0") + Tag("4", "Counter", "Int", "%MW10") + "</ObjectList></SW.Tags.PlcTagTable>");
        private static string Tag(string id, string name, string type, string address) => "<SW.Tags.PlcTag ID='" + id + "' CompositionName='Tags'><AttributeList><Name>" + name + "</Name><DataType>" + type + "</DataType><LogicalAddress>" + address + "</LogicalAddress></AttributeList></SW.Tags.PlcTag>";
        internal static string Screen => Wrap("<Hmi.Screen.Screen ID='0'><AttributeList><Name>Main</Name><Number>1</Number><Width>800</Width><Height>480</Height><BackColor>0</BackColor></AttributeList><ObjectList><Hmi.Screen.ScreenLayer ID='1' CompositionName='Layers'><AttributeList><Name>Layer_1</Name></AttributeList><ObjectList>" +
            "<Hmi.Screen.IOField ID='2' CompositionName='ScreenItems'><AttributeList><Name>PrototypeField</Name><Left>10</Left><Top>20</Top><Width>100</Width><Height>30</Height></AttributeList><LinkList><Tag TargetID='@OpenLink'><Name>Count</Name></Tag></LinkList></Hmi.Screen.IOField>" +
            "<Hmi.Screen.Button ID='3' CompositionName='ScreenItems'><AttributeList><Name>PrototypeButton</Name><Left>10</Left><Top>80</Top><Width>120</Width><Height>40</Height><Text>启动</Text></AttributeList><LinkList><Tag TargetID='@OpenLink'><Name>Motor_Run</Name></Tag></LinkList></Hmi.Screen.Button>" +
            "</ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen>");
        internal static string HmiTagTable => Wrap("<Hmi.Tag.TagTable ID='0'><AttributeList><Name>DefaultTags</Name></AttributeList><ObjectList>" + HmiTag("1", "Motor_Run", "MotorRun", "Bool") + HmiTag("2", "Count", "Counter", "Int") + "</ObjectList></Hmi.Tag.TagTable>");
        private static string HmiTag(string id, string name, string symbol, string type) => "<Hmi.Tag.Tag ID='" + id + "' CompositionName='Tags'><AttributeList><Name>" + name + "</Name><LogicalAddress/></AttributeList><LinkList><Connection TargetID='@OpenLink'><Name>PLC_Connection</Name></Connection><ControllerTag TargetID='@OpenLink'><Name>" + symbol + "</Name></ControllerTag><DataType TargetID='@OpenLink'><Name>" + type + "</Name></DataType><HmiDataType TargetID='@OpenLink'><Name>" + type + "</Name></HmiDataType></LinkList></Hmi.Tag.Tag>";
        internal static MockProjectState CreateProject(MockPanel? panel = null)
        {
            panel ??= MockPanel.Get(null);
            string screen = panel.Model == MockPanel.DefaultModel ? Screen : Screen
                .Replace("<Width>800</Width>", "<Width>" + panel.Width.ToString(CultureInfo.InvariantCulture) + "</Width>")
                .Replace("<Height>480</Height>", "<Height>" + panel.Height.ToString(CultureInfo.InvariantCulture) + "</Height>");
            return new MockProjectState
            {
                PanelModel = panel.Model == MockPanel.DefaultModel ? null : panel.Model,
                Resources = new List<MockProjectResource>
                {
                    Resource("PLC_1", PlcBlocks, "Main_LAD", "Siemens.Engineering.SW.Blocks.FC", "xml", Lad),
                    Resource("PLC_1", PlcBlocks, "FC_Main", "Siemens.Engineering.SW.Blocks.FC", "scl", Scl),
                    Resource("PLC_1", PlcTags, "DefaultTags", "Siemens.Engineering.SW.Tags.PlcTagTable", "xml", TagTable),
                    Resource("HMI_1", Screens, "Main", "Siemens.Engineering.Hmi.Screen.Screen", "xml", screen),
                    Resource("HMI_1", HmiTags, "DefaultTags", "Siemens.Engineering.Hmi.Tag.TagTable", "xml", HmiTagTable)
                }
            };
        }
        internal static MockProjectResource Resource(string target, string collection, string name, string type, string format, string content) => new MockProjectResource {
            TargetId = target, Path = collection + "/n:" + System.Uri.EscapeDataString(name), Name = name, NativeType = type, Format = format, Content = content
        };
    }
}
