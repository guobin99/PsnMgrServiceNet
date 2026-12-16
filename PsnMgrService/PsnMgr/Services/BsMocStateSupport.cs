using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 消费终端机型口径（文档 11.4，uMocSet.pas 第 125 行下拉字符串确证）。
    /// 序号 1–11 直接绑定 KQ_UseType 的 Values，F5501/F5502 是 4 而不是 2，
    /// 早前版本整体后移一位，会连带影响增量下发询问、生物识别管辖范围与机型 4 的特殊拦截。
    /// 消费模式可选值按机型分组配置化（文档 V1106 与 Q06），不写死在页面。
    /// </summary>
    public static class ConsumeMoc
    {
        /// <summary>机型文案。Group 用于消费模式联动，与 CS 的三组分支一一对应。</summary>
        public static readonly (int useType, string label, string group)[] UseTypes =
        {
            (1, "IC/ID", "IC"),
            (2, "人脸 F5503", "F03"),
            (3, "人脸 F5504", "F04"),
            (4, "人脸 F5501/F5502", "F01"),
            (5, "人脸 F2201/F2202", "F21"),
            (6, "人脸 5506", "F506"),
            (7, "人脸 2203", "F203"),
            (8, "手持机 5589", "HAND"),
            (9, "5550", "M5550"),
            (10, "掌静脉 P5201/P5202", "P52"),
            (11, "掌静脉 5550P", "P5550"),
        };

        public static string Label(int useType)
        {
            foreach (var item in UseTypes)
            {
                if (item.useType == useType) return item.label;
            }
            return "未知机型(" + useType.ToString(CultureInfo.InvariantCulture) + ")";
        }

        /// <summary>MODE_SF 默认全集（参数缺失时兜底）：0 记次、1 计份、2 键值、3 金额、4 菜谱、5 时长、6 自定义单价、255 餐别模式。</summary>
        public static readonly int[] AllModes = { 0, 1, 2, 3, 4, 5, 6, 255 };

        /// <summary>
        /// 机型可用消费模式：严格对齐 CS uMocSetSF.pas 的 fnCheckBeforePost 分支（原来错误地写成
        /// useType==1 ? [0,1,2,3] : [1,3]，与 CS 的分组校验完全不符）。
        /// 机型 4/10 → 0计次、1计份、3金额、6自定义单价；机型 5/7 → 0计次、3金额、4菜谱、6自定义单价；
        /// 机型 6/9 → 禁止 5时长，其余放开；机型 1/2/3/8 及项目扩展 11 不限制（CS 对这些机型没有拦截分支）。
        /// </summary>
        public static int[] AllowedModes(int useType)
        {
            if (useType == 4 || useType == 10) return new[] { 0, 1, 3, 6 };
            if (useType == 5 || useType == 7) return new[] { 0, 3, 4, 6 };
            if (useType == 6 || useType == 9) return AllModes.Where(m => m != 5).ToArray();
            return AllModes;
        }

        public static bool IsValidMode(int useType, int mode)
        {
            return Array.IndexOf(AllowedModes(useType), mode) >= 0;
        }

        /// <summary>生物识别管辖范围：KQ_UseType 2–11；1 为 IC/ID，由采集服务负责（文档 V1301）。</summary>
        public static bool IsBiometric(int useType)
        {
            return useType >= 2 && useType <= 11;
        }

        /// <summary>机型 4 不支持“上传员工信息、删除终端人员”等按人操作（文档 V1303，源码 fnMocBear 只拦 4）。</summary>
        public static bool SupportsPersonOps(int useType)
        {
            return useType != 4;
        }

        /// <summary>服务端通道：6、7、8、9、10、11 走消费服务；其余机型走直连指令（文档 V1304，源码 fnConServer）。</summary>
        public static bool UseServerChannel(int useType)
        {
            return useType >= 6 && useType <= 11;
        }

        /// <summary>下传名单前是否需要询问全量/增量：机型 4 与人脸、手持、掌静脉系列要问，IC/ID 直接全量（文档 14.4）。</summary>
        public static bool AskIncrement(int useType)
        {
            return useType >= 4 && useType <= 11;
        }

        public static object[] ModeCapabilities()
        {
            return UseTypes.Select(item => (object)new
            {
                value = item.useType,
                label = item.label,
                group = item.group,
                modes = AllowedModes(item.useType),
            }).ToArray();
        }
    }

    /// <summary>
    /// 消费模式目录：值与显示名取自系统参数 ST_SysParam.MODE_SF（CS uPublic.pdGetConsumeModeList 同口径）。
    /// Param_Value 提供值集、Param_Name 提供按位置一一对应的显示名；最后一项“餐别模式”无 “N:” 前缀，对应值 255。
    /// 读不到参数时回退到文档默认值，保证界面永不空。
    /// </summary>
    public static class BsConsumeModeCatalog
    {
        public sealed class ModeRow
        {
            public int value { get; set; }
            public string label { get; set; }
            public string hint { get; set; }
        }

        private static readonly Dictionary<int, string> DefaultHints = new Dictionary<int, string>
        {
            { 0, "按次数扣款，单价取餐别价格" },
            { 1, "按份数扣款，单价取餐别价格" },
            { 2, "按键位取金额，需配置键值组" },
            { 3, "按输入金额扣款" },
            { 4, "按餐别菜谱消费" },
            { 5, "按消费时长扣款" },
            { 6, "按自定义单价扣款" },
            { 255, "按餐别自身配置的模式消费" },
        };

        private sealed class SysParamRow
        {
            public string paramValue { get; set; }
            public string paramName { get; set; }
        }

        /// <summary>读取 MODE_SF；值集与标签按分号拆分后按下标配对。</summary>
        public static List<ModeRow> Load(SqlSession db)
        {
            var row = db.QuerySingle<SysParamRow>(
                "SELECT Param_Value AS paramValue, Param_Name AS paramName FROM dbo.ST_SysParam WHERE Param_Code = 'MODE_SF'");
            if (row == null || string.IsNullOrWhiteSpace(row.paramValue)) return Defaults();
            var values = row.paramValue.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => v.Trim()).ToArray();
            var names = (row.paramName ?? string.Empty).Split(new[] { ';' });
            var result = new List<ModeRow>();
            for (int i = 0; i < values.Length; i++)
            {
                int code;
                if (!int.TryParse(values[i], out code)) continue;
                var label = i < names.Length && names[i].Trim().Length > 0
                    ? names[i].Trim() : "模式" + code.ToString(CultureInfo.InvariantCulture);
                var colon = label.IndexOf(':');
                if (colon >= 0) label = label.Substring(colon + 1).Trim();
                string hint;
                result.Add(new ModeRow
                {
                    value = code,
                    label = label,
                    hint = DefaultHints.TryGetValue(code, out hint) ? hint : string.Empty,
                });
            }
            return result.Count > 0 ? result : Defaults();
        }

        /// <summary>模式值集（仅 value），用于下拉选项与合法性校验。</summary>
        public static int[] Values(SqlSession db)
        {
            return Load(db).Select(item => item.value).ToArray();
        }

        /// <summary>机型可用模式：CS 规则与 MODE_SF 值集的交集，校验与下拉共用同一口径。</summary>
        public static int[] AllowedModes(SqlSession db, int useType)
        {
            var sf = Values(db);
            return ConsumeMoc.AllowedModes(useType).Where(sf.Contains).ToArray();
        }

        /// <summary>下拉选项：value + label，按 MODE_SF 中定义顺序。</summary>
        public static object[] Options(SqlSession db)
        {
            return Load(db).Select(item => (object)new { value = item.value, label = item.label }).ToArray();
        }

        /// <summary>机型能力：modes 为 CS 规则与 MODE_SF 值集的交集。</summary>
        public static object[] Capabilities(SqlSession db)
        {
            var sf = Values(db);
            return ConsumeMoc.UseTypes.Select(item => (object)new
            {
                value = item.useType,
                label = item.label,
                group = item.group,
                modes = ConsumeMoc.AllowedModes(item.useType).Where(sf.Contains).ToArray(),
            }).ToArray();
        }

        /// <summary>展示文案：优先取 MODE_SF 标签，缺失时回退默认值。</summary>
        public static string Text(SqlSession db, int mode)
        {
            var item = Load(db).FirstOrDefault(m => m.value == mode);
            if (item != null) return item.label;
            return "模式" + mode.ToString(CultureInfo.InvariantCulture);
        }

        private static List<ModeRow> Defaults()
        {
            var labels = new Dictionary<int, string>
            {
                { 0, "记次" }, { 1, "记份" }, { 2, "键值" }, { 3, "金额" },
                { 4, "菜谱" }, { 5, "时长" }, { 6, "自定义单价" }, { 255, "餐别模式" },
            };
            var result = new List<ModeRow>();
            foreach (var code in ConsumeMoc.AllModes)
            {
                string label, hint;
                result.Add(new ModeRow
                {
                    value = code,
                    label = labels.TryGetValue(code, out label) ? label : "模式" + code.ToString(CultureInfo.InvariantCulture),
                    hint = DefaultHints.TryGetValue(code, out hint) ? hint : string.Empty,
                });
            }
            return result;
        }
    }

    /// <summary>
    /// 消费服务取址（文档 3.6）：先看 Consume.Service.Host/Port 覆盖，再查 XF_Collect 中
    /// ISNULL(Chg_Status,0)=1 的唯一一条记录，最后退回 127.0.0.1:1868（源码默认值）。
    /// 启用记录多于一条时拒绝执行——否则指令可能打到另一套服务上，且无法从回包里看出打错了。
    /// </summary>
    public sealed class MocServiceAddress
    {
        public string host { get; set; }
        public int port { get; set; }
        public string source { get; set; }

        /// <summary>收集端（Chg_Status=0）只发不收：源码 uCollect.fnMsgToCollect 发送后立即 close，不读回包。</summary>
        public bool noReply { get; set; }
    }

    /// <summary>XF_Collect 取址行；useType/systemNo 来自 ST_MOC，用于按机型选通道。</summary>
    public sealed class MocChannelRow
    {
        public string code { get; set; }
        public string name { get; set; }
        public int cnt { get; set; }
        public int useType { get; set; }
        public string systemNo { get; set; }
    }

    public static class MocService
    {
        public const int DefaultPort = 1868;

        /// <summary>兼容旧调用：不确定终端时按人脸通道（Chg_Status=1）取址。</summary>
        public static MocServiceAddress Resolve(SqlSession db, out string error)
        {
            return Resolve(db, null, out error);
        }

        /// <summary>
        /// 按终端机型取服务地址，与源码 uCollect.fnSendCollectMsg 一致：
        /// 人脸/指纹/掌静脉（KQ_UseType in 4,5,6,61,7,8,9,10,11 且 System_No 属于 SF/LH/CZ）走
        /// Chg_Status=1（ConsumeAndSvr），其余（IC/ID 卡消费机等）走 Chg_Status=0（Collect）。
        /// Collect 通道在源码里只发不收，故 noReply=true，避免无谓地等满超时再报失败。
        /// </summary>
        public static MocServiceAddress Resolve(SqlSession db, string mocNo, out string error)
        {
            error = null;

            var host = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Service.Host'") as string;
            var portText = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Service.Port'") as string;
            if (!string.IsNullOrWhiteSpace(host))
            {
                var port = DefaultPort;
                if (!string.IsNullOrWhiteSpace(portText))
                {
                    int parsed;
                    if (int.TryParse(portText.Trim(), out parsed) && parsed > 0) port = parsed;
                }
                return new MocServiceAddress { host = host.Trim(), port = port, source = "配置项 Consume.Service.Host" };
            }

            var no = ConsumeRules.Trim(mocNo);
            var useType = -1;
            var systemNo = "";
            if (no.Length > 0)
            {
                var moc = db.Query<MocChannelRow>(@"
SELECT ISNULL(CONVERT(int, KQ_UseType), -1) AS useType, ISNULL(System_No, '') AS systemNo
  FROM dbo.ST_MOC WHERE MOC_No = @no", SqlSession.P("@no", no)).FirstOrDefault();
                if (moc != null)
                {
                    useType = moc.useType;
                    systemNo = moc.systemNo ?? "";
                }
            }

            var rows = db.Query<MocChannelRow>(@"
SELECT IP_Addr AS code, CONVERT(varchar(10), Com_Port) AS name, ISNULL(Chg_Status, 0) AS cnt
  FROM dbo.XF_Collect
 ORDER BY ID_KEY");
            if (rows.Count == 0)
            {
                return new MocServiceAddress { host = "127.0.0.1", port = DefaultPort, source = "源码默认值 127.0.0.1:1868" };
            }

            var wantFace = no.Length == 0 || IsFaceChannel(useType, systemNo);
            MocChannelRow picked;
            if (rows.Count == 1)
            {
                picked = rows[0];
            }
            else
            {
                picked = rows.FirstOrDefault(r => r.cnt == (wantFace ? 1 : 0));
                if (picked == null)
                {
                    error = wantFace
                        ? "XF_Collect 缺少 Chg_Status=1 的通道记录，人脸/指纹终端无法下发"
                        : "XF_Collect 缺少 Chg_Status=0 的通道记录，IC/ID 卡终端无法下发";
                    return null;
                }
            }

            var ip = ConsumeRules.Trim(picked.code);
            if (ip.Length == 0)
            {
                error = "XF_Collect 的通道记录未填写 IP 地址";
                return null;
            }
            var portValue = DefaultPort;
            int parsedPort;
            if (int.TryParse(ConsumeRules.Trim(picked.name), out parsedPort) && parsedPort > 0) portValue = parsedPort;
            return new MocServiceAddress
            {
                host = ip,
                port = portValue,
                source = picked.cnt == 1 ? "XF_Collect 人脸/指纹通道" : "XF_Collect 收集端通道",
                noReply = picked.cnt != 1,
            };
        }

        /// <summary>源码规则：KQ_UseType 4/5/6/61/7/8/9/10/11 且 System_No 为 SF/LH/CZ 走消费服务，其余走收集端。</summary>
        private static bool IsFaceChannel(int useType, string systemNo)
        {
            var sys = (systemNo ?? "").Trim().ToUpperInvariant();
            var isFaceType = useType == 4 || useType == 5 || useType == 6 || useType == 61 || (useType >= 7 && useType <= 11);
            return isFaceType && (sys == "SF" || sys == "LH" || sys == "CZ");
        }

        /// <summary>
        /// 枚举 XF_Collect 中所有收集端（Chg_Status=0）通道，用于向"只发不收"的服务广播控制命令（实时日志开关）。
        /// CS 原版 fnIsShowXFLog → fnMocControl(4) 对空 MocNo 遍历全部 XF_Collect 行发送；
        /// 回包通道（Chg_Status=1）的 5/6 号动作是空分支，发了只会空等回包超时，故这里只取收集端通道。
        /// 不受 Consume.Service.Host 覆盖影响——该配置只针对下发指令，广播必须覆盖每一条收集端通道。
        /// </summary>
        public static List<MocServiceAddress> ResolveNoReplyChannels(SqlSession db)
        {
            var rows = db.Query<MocChannelRow>(@"
SELECT IP_Addr AS code, CONVERT(varchar(10), Com_Port) AS name, ISNULL(Chg_Status, 0) AS cnt
  FROM dbo.XF_Collect
 WHERE ISNULL(Chg_Status, 0) = 0
 ORDER BY ID_KEY");
            var list = new List<MocServiceAddress>();
            foreach (var row in rows)
            {
                var ip = ConsumeRules.Trim(row.code);
                if (ip.Length == 0) continue;
                var port = DefaultPort;
                int parsed;
                if (int.TryParse(ConsumeRules.Trim(row.name), out parsed) && parsed > 0) port = parsed;
                list.Add(new MocServiceAddress
                {
                    host = ip,
                    port = port,
                    source = "XF_Collect 收集端通道",
                    noReply = true,
                });
            }
            return list;
        }
    }

    /// <summary>
    /// BS 侧的动作枚举：业务代码只认语义，不出现裸数字。
    /// CS 两套封装的动作码基数不同（uMocState 下传参数是 0、uFPManagerXF 是 1），
    /// 由 <see cref="MocCommand.Map"/> 按服务版本映射，换服务只改配置。
    /// </summary>
    public enum MocAction
    {
        PushParam = 1,
        PushList = 2,
        CollectOffline = 3,
        ShowLog = 4,
        StopLog = 5,
        DeletePerson = 6,
        ClearPerson = 7,
        UploadCache = 8,
    }

    /// <summary>一条指令的执行结果；messages 为服务端逐条进度文案，按顺序透传到页面。</summary>
    public sealed class MocCommandResult
    {
        public bool ok { get; set; }
        public string message { get; set; }
        public List<string> messages { get; set; }
        public int elapsedMs { get; set; }

        public MocCommandResult()
        {
            message = string.Empty;
            messages = new List<string>();
        }
    }

    public static class MocCommand
    {
        /// <summary>
        /// 回包超时按动作区分：全量下传名单是几千条逐条下发（本环境 7070 人），
        /// 沿用 60 秒必然误判失败；收集脱机/批量删人也偏长。其余动作仍是 60 秒。
        /// </summary>
        private static int TimeoutFor(string actionName)
        {
            switch (actionName)
            {
                // 全量名单逐人下发，1400 人实测约 1 人/2–3 秒，一小时量级；给 1 小时上限。
                // 按人下发（报文带 IDS）时只处理选中人员，通常秒级返回。
                case "PushList": return 3600;
                // 下载人员：服务端按 ST_Person 逐人从终端取回，全员下载同样是小时级。
                case "DownloadPerson": return 3600;
                case "CollectOffline":
                case "DeletePerson":
                case "ClearPerson": return 600;
                default: return 60;
            }
        }

        /// <summary>
        /// 动作码映射（文档 14.5）。MocState 与 FpManager 两套编码，按配置覆盖。
        /// 重要：消费服务端 ConsumeAndSvr 收到首字节后会做 iAction=iAction-1 再 switch，
        /// 因此这里必须发 1 基编码（与 uFPManagerXF 一致）：下传参数=1、下传名单=3、收集脱机=4。
        /// 实测：发 2 时空回包（落到服务端 case1 空操作，名单根本没下发），发 3 才真正进入下传名单。
        /// 旧代码误用了 uMocState 的 0 基常量直接发送，导致下传名单失效、收集脱机错发成下传名单。
        /// </summary>
        private static readonly Dictionary<string, (byte action, byte mode)> MocState =
            new Dictionary<string, (byte action, byte mode)>(StringComparer.OrdinalIgnoreCase)
            {
                { "PushParam", (1, 0) },
                { "UploadCache", (1, 0) },
                { "PushList", (3, 0) },
                { "CollectOffline", (4, 0) },
                { "ShowLog", (5, 0) },
                { "StopLog", (6, 0) },
            };

        private static readonly Dictionary<string, (byte action, byte mode)> FpManager =
            new Dictionary<string, (byte action, byte mode)>(StringComparer.OrdinalIgnoreCase)
            {
                { "PushParam", (1, 0) },
                { "CollectOffline", (4, 0) },
                { "PushList", (3, 1) },
                { "DeletePerson", (7, 0) },
                { "ClearPerson", (8, 0) },
                // 下载人员：CS uFPManagerXF.btnGetEnrollData 发 fnExecServerCmd(9, 1, Person_ID)，
                // 服务端 case 8 为「下载人员信息（人脸特征值）」。缺这条映射会让页面按钮直接报“未提供动作码”。
                { "DownloadPerson", (9, 1) },
            };

        /// <summary>
        /// 取动作码。increment 只对下传名单有意义：1 全量、2 增量（uFPManagerXF 的 mode 约定）。
        /// 配置项 Consume.ActionMap 形如 {"PushList":{"action":3,"mode":1}}，用于现场服务版本变更时兜底。
        /// </summary>
        public static (byte action, byte mode)? Map(string actionName, bool increment, string mapJson, string flavor)
        {
            if (!string.IsNullOrWhiteSpace(mapJson))
            {
                try
                {
                    var document = JObject.Parse(mapJson);
                    var node = document[actionName] as JObject;
                    if (node != null && node["action"] != null)
                    {
                        var act = node.Value<int?>("action") ?? 0;
                        var mode = node.Value<int?>("mode") ?? 0;
                        return ((byte)act, (byte)mode);
                    }
                }
                catch
                {
                    // 配置写坏时退回内置映射，不让整页不可用
                }
            }

            var table = string.Equals(flavor, "FpManager", StringComparison.OrdinalIgnoreCase) ? FpManager : MocState;
            (byte action, byte mode) pair;
            if (!table.TryGetValue(actionName, out pair)) return null;
            if (actionName == "PushList" && increment) pair = (pair.action, 2);
            return pair;
        }

        /// <summary>
        /// 发送一条指令并等到该终端结束。报文为 Chr(Action)+Chr(Mode)+Moc_No+Param 定长拼接；
        /// 回包以 ^ 分隔，单条形如 moc_no=SF0001|end=1|msg=...|rlt=1。
        /// </summary>
        public static MocCommandResult Send(MocServiceAddress address, string actionName, string mocNo, bool increment,
            string mapJson, string flavor, int timeoutSec = 0, string ids = null)
        {
            var result = new MocCommandResult();
            var stopwatch = Stopwatch.StartNew();
            if (timeoutSec <= 0) timeoutSec = TimeoutFor(actionName);
            var mapped = Map(actionName, increment, mapJson, flavor);
            if (mapped == null)
            {
                result.message = "服务版本未提供动作 " + actionName + " 的码值映射，请检查 Consume.ActionMap 配置";
                return result;
            }

            var no = ConsumeRules.Trim(mocNo);
            var buffer = BuildRequest(mapped.Value.action, mapped.Value.mode, no, ids);

            try
            {
                using (var client = new TcpClient())
                {
                    var connect = client.ConnectAsync(address.host, address.port);
                    if (!connect.Wait(TimeSpan.FromSeconds(3)))
                    {
                        result.message = string.Format(CultureInfo.InvariantCulture,
                            "连接消费服务 {0}:{1} 超时（{2}）", address.host, address.port, address.source);
                        return result;
                    }

                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = Math.Max(1000, timeoutSec * 1000);
                        stream.Write(buffer, 0, buffer.Length);
                        stream.Flush();

                        // 收集端（Chg_Status=0）在源码里只发不收，硬等回包必然“等待回包超时”。
                        if (address.noReply)
                        {
                            result.ok = true;
                            result.message = "已发送到收集服务（该通道不回包，终端执行未确认）";
                            result.elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                            return result;
                        }

                        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
                        var pending = new StringBuilder();
                        var chunk = new byte[4096];
                        while (DateTime.UtcNow < deadline)
                        {
                            stream.ReadTimeout = (int)Math.Max(500, (deadline - DateTime.UtcNow).TotalMilliseconds);
                            int read;
                            try
                            {
                                read = stream.Read(chunk, 0, chunk.Length);
                            }
                            catch (IOException)
                            {
                                break;
                            }
                            if (read <= 0) break;

                            pending.Append(Encoding.Default.GetString(chunk, 0, read));
                            var text = pending.ToString();
                            var records = text.Split('^');
                            // 末段可能被截断，留到下一轮再拼
                            pending.Clear();
                            pending.Append(records[records.Length - 1]);

                            foreach (var record in records.Take(records.Length - 1))
                            {
                                var parsed = ParseRecord(record);
                                if (parsed == null) continue;
                                if (!string.IsNullOrEmpty(parsed.Value.msg)) result.messages.Add(parsed.Value.msg);
                                if (parsed.Value.ended)
                                {
                                    result.ok = parsed.Value.success;
                                    result.message = string.IsNullOrEmpty(parsed.Value.msg)
                                        ? (parsed.Value.success ? "执行成功" : "执行失败")
                                        : parsed.Value.msg;
                                    result.elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                                    return result;
                                }
                            }

                            if (text.IndexOf("end=1", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                var endedRecord = text.Split('^')
                                    .FirstOrDefault(r => r.IndexOf("end=1", StringComparison.OrdinalIgnoreCase) >= 0);
                                var last = ParseRecord(endedRecord ?? string.Empty);
                                result.ok = last != null && last.Value.success;
                                result.message = last != null && !string.IsNullOrEmpty(last.Value.msg)
                                    ? last.Value.msg
                                    : (result.ok ? "执行成功" : "执行失败");
                                result.elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                                return result;
                            }
                        }

                        result.ok = false;
                        result.message = result.messages.Count > 0
                            ? "等待回包超时，最后一条进度：" + result.messages[result.messages.Count - 1]
                            : string.Format(CultureInfo.InvariantCulture, "等待回包超时（{0}s）", timeoutSec);
                        result.elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                result.ok = false;
                result.message = string.Format(CultureInfo.InvariantCulture,
                    "指令发送失败（{0}:{1}）：{2}", address.host, address.port, ex.Message);
                result.elapsedMs = (int)stopwatch.ElapsedMilliseconds;
                return result;
            }
        }

        /// <summary>Chr(Action)+Chr(Mode)+Moc_No+Param；Moc_No 为空表示作用于服务端全局。</summary>
        /// <summary>
        /// 报文：[动作][模式][6 位终端号][可选人员 ID 列表]。服务端从偏移 8 起按 UTF-8 取 IDS，
        /// 仅对下传名单/删除员工/下载人员三个动作生效（Main.cs 的 sIDs）。ID 指 ST_Person.Person_ID。
        /// </summary>
        private static byte[] BuildRequest(byte action, byte mode, string mocNo, string ids = null)
        {
            var head = new[] { action, mode };
            var tail = Encoding.ASCII.GetBytes(mocNo);
            var idBytes = string.IsNullOrWhiteSpace(ids) ? new byte[0] : Encoding.ASCII.GetBytes(ids);
            var buffer = new byte[head.Length + tail.Length + idBytes.Length];
            head.CopyTo(buffer, 0);
            tail.CopyTo(buffer, head.Length);
            if (idBytes.Length > 0) idBytes.CopyTo(buffer, head.Length + tail.Length);
            return buffer;
        }

        /// <summary>解析 moc_no=..|end=0|msg=..|rlt=1；rlt=1 成功，end=1 该终端处理完毕。</summary>
        private static (string mocNo, bool ended, bool success, string msg)? ParseRecord(string record)
        {
            var text = (record ?? string.Empty).Trim();
            if (text.Length == 0) return null;

            var mocNo = string.Empty;
            var msg = string.Empty;
            var ended = false;
            var success = false;
            var hasField = false;

            foreach (var part in text.Split('|'))
            {
                var item = part.Trim();
                if (item.Length == 0) continue;
                var index = item.IndexOf('=');
                if (index <= 0) continue;
                hasField = true;
                var key = item.Substring(0, index).Trim().ToLowerInvariant();
                var value = item.Substring(index + 1).Trim();
                switch (key)
                {
                    case "moc_no":
                        mocNo = value;
                        break;
                    case "end":
                        ended = value == "1";
                        break;
                    case "rlt":
                        success = value == "1";
                        break;
                    case "msg":
                        msg = value;
                        break;
                }
            }

            if (!hasField) return null;
            return (mocNo, ended, success, msg);
        }
    }

    /// <summary>
    /// 端机状态动作作业（BS_MaintJob + BS_MaintJobItem，Job_Type 取 mocstate）。
    /// 受理即返回，执行在后台线程按台推进：每台先拿 BS_MocExt.Sync_Lock，再发指令、写回结果。
    /// 与档案侧 BS_TerminalSyncTask 共用同一把锁，避免“档案下发刚发一半、运维又全量重推”。
    /// </summary>
    public static class MocJob
    {
        public const string JobType = "mocstate";

        /// <summary>
        /// 动作子类型（文档 14.4 的 Sub_Type）。文档写的是“Job_Type=31 + Sub_Type”，
        /// 但 BS_MaintJob.Job_Type 既有的取值是字符串（维护模块用 'backup'），改成数字会破坏既有查询
        /// 与既有数据，所以大类仍用 'mocstate'，具体动作落 Sub_Type，语义不缺。
        /// </summary>
        public const int SubPushParam = 1;
        public const int SubPushList = 2;
        public const int SubCollectOffline = 3;
        public const int SubUploadCache = 4;

        public static int Create(SqlSession db, string actionName, string jobName, int subType,
            IReadOnlyCollection<string> mocNos, string parametersJson, string userNo)
        {
            // 主键必须在 INSERT 的同一语句内取回：SCOPE_IDENTITY() 依赖“同一作用域最后一次插入”，
            // 拆成 Exec + 独立 Scalar 两条命令时，运行环境（连接重置/批处理作用域）可能返回 NULL→0，
            // 造成明细 Job_ID=0、作业状态卡 0、前端 /jobs/0 轮询 404。OUTPUT INSERTED 是语句级原子取回，无此风险。
            var jobId = db.ScalarInt(@"INSERT INTO dbo.BS_MaintJob (Job_Type, Sub_Type, Job_Name, Params_Json, Status, Progress, Create_User, Create_Time)
OUTPUT INSERTED.Job_ID
VALUES (@type, @sub, @name, @params, 0, @progress, @user, GETDATE())",
                SqlSession.P("@type", JobType),
                SqlSession.P("@sub", subType),
                SqlSession.P("@name", ConsumeRules.Cut(jobName, 100)),
                SqlSession.P("@params", parametersJson),
                SqlSession.P("@progress", 0),
                SqlSession.P("@user", ConsumeRules.Cut(userNo, 20)));
            foreach (var mocNo in mocNos)
            {
                db.Exec(@"INSERT INTO dbo.BS_MaintJobItem (Job_ID, MOC_No, Status, Retry_Count) VALUES (@job, @moc, 0, 0)",
                    SqlSession.P("@job", jobId),
                    SqlSession.P("@moc", ConsumeRules.Cut(mocNo, 6)));
            }

            return jobId;
        }

        /// <summary>后台执行：两套后端都用独立会话，唯一的差异在启动方式（NetCore 用 Task.Run）。</summary>
        public static void Start(int jobId, string actionName, bool increment, string flavor)
        {
            Task.Run(() =>
            {
                try
                {
                    using (var db = SqlAccess.Open())
                    {
                        Run(db, jobId, actionName, increment, flavor);
                    }
                }
                catch
                {
                    // 执行器内部已逐台写回失败原因，这里只防止线程异常影响进程
                }
            });
        }

        public static void Run(SqlSession db, int jobId, string actionName, bool increment, string flavor)
        {
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 0 WHERE Job_ID = @id AND Status = 0",
                SqlSession.P("@id", jobId));

            var items = db.Query<ConsumeJobItemRow>(
                "SELECT Item_ID AS itemId, MOC_No AS mocNo, Status AS status FROM dbo.BS_MaintJobItem WHERE Job_ID = @id ORDER BY Item_ID",
                SqlSession.P("@id", jobId));

            var mapJson = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.ActionMap'") as string;
            string addressError;
            var address = MocService.Resolve(db, out addressError);

            var done = 0;
            foreach (var item in items)
            {
                if (item.status != 0 && item.status != 3) continue;
                done++;
                Execute(db, jobId, item, actionName, increment, flavor, address, addressError, mapJson);
                var progress = items.Count == 0 ? 100 : done * 100 / items.Count;
                db.Exec("UPDATE dbo.BS_MaintJob SET Progress = @p WHERE Job_ID = @id",
                    SqlSession.P("@p", progress), SqlSession.P("@id", jobId));
            }

            Finish(db, jobId);
        }

        private static void Execute(SqlSession db, int jobId, ConsumeJobItemRow item, string actionName, bool increment,
            string flavor, MocServiceAddress address, string addressError, string mapJson)
        {
            var mocNo = ConsumeRules.Trim(item.mocNo);
            db.Exec("UPDATE dbo.BS_MaintJobItem SET Status = 1, Start_Time = GETDATE(), Message = N'执行中' WHERE Item_ID = @id",
                SqlSession.P("@id", item.itemId));

            string failure = null;
            MocCommandResult result = null;

            if (address == null)
            {
                failure = addressError ?? "无法确定消费服务地址";
            }
            else
            {
                var busy = db.Scalar("SELECT TOP 1 Comm_Content FROM dbo.ST_MOC WHERE MOC_No = @no",
                    SqlSession.P("@no", mocNo)) as string;
                // 逐台取址：人脸机走消费服务、IC/ID 卡机走收集端，不能整批共用同一个地址。
                string targetError;
                var target = MocService.Resolve(db, mocNo, out targetError) ?? address;
                var commStatus = db.ScalarInt("SELECT ISNULL(CONVERT(int, Comm_Status), 0) FROM dbo.ST_MOC WHERE MOC_No = @no",
                    SqlSession.P("@no", mocNo));

                if (IsBusy(busy))
                {
                    failure = "该终端正在被 CS 端或其他请求操作（Comm_Content 含进行中文案），请稍后重试";
                }
                else if (target == null)
                {
                    failure = targetError ?? "无法确定消费服务地址";
                }
                else if (commStatus != 1)
                {
                    // 长耗时动作已放宽超时，脱机终端若不先拦下，会白等十几分钟。
                    // 收集端(noReply)通道也按 Comm_Status 判脱机：命令投递到收集服务不等于终端执行成功。
                    failure = "终端当前为脱机状态，请联机后再下发";
                }
                else
                {
                    // CS 新建的终端在 BS_MocExt 可能没有扩展行；直接 UPDATE 影响 0 行会被误判为“有进行中作业”。
                    // MocLock.Acquire 先按主键补行再抢锁，只有真正锁被占用时才返回 0。
                    var locked = MocLock.Acquire(db, mocNo);
                    if (locked == 0)
                    {
                        failure = "该终端有进行中的下发作业，请等待完成后再试";
                    }
                    else
                    {
                        try
                        {
                            result = MocCommand.Send(target, actionName, mocNo, increment, mapJson, flavor);
                            if (!result.ok) failure = result.message;
                        }
                        finally
                        {
                            MocLock.Release(db, mocNo);
                        }
                    }
                }
            }

            var status = failure == null ? 2 : 3;
            var message = failure ?? (result == null ? "执行成功" : result.message);

            db.Exec(@"UPDATE dbo.BS_MaintJobItem
   SET Status = @st, Message = @msg, Finish_Time = GETDATE(),
       Retry_Count = CASE WHEN @st = 3 THEN Retry_Count + 1 ELSE Retry_Count END
 WHERE Item_ID = @id",
                SqlSession.P("@st", status),
                SqlSession.P("@msg", ConsumeRules.Cut(message, 500)),
                SqlSession.P("@id", item.itemId));

            // 参数下发成功才回写 CS 的下发结果字段；BS 只在自己的动作上写，不与 CS 争抢
            if (status == 2 && actionName == "PushParam")
            {
                db.Exec("UPDATE dbo.ST_MOC SET Download_Status = 1, Download_Time = GETDATE() WHERE MOC_No = @no",
                    SqlSession.P("@no", mocNo));
            }

            db.Exec(@"INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time)
VALUES (@job, @step, @msg, NULL, GETDATE())",
                SqlSession.P("@job", jobId),
                SqlSession.P("@step", status == 2 ? "ITEM_OK" : "ITEM_FAIL"),
                SqlSession.P("@msg", ConsumeRules.Cut(mocNo + " " + message, 1000)));
        }

        /// <summary>Comm_Content 是 CS 判定“正在操作”的协议字段，BS 沿用同一条规则，避免两路指令叠加。</summary>
        public static bool IsBusy(string commContent)
        {
            var text = ConsumeRules.Trim(commContent);
            return text.IndexOf("Connect To CRC", StringComparison.OrdinalIgnoreCase) >= 0
                   || text.IndexOf("正在", StringComparison.Ordinal) >= 0;
        }

        private static void Finish(SqlSession db, int jobId)
        {
            var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Job_ID = @id", SqlSession.P("@id", jobId));
            var ok = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Job_ID = @id AND Status = 2", SqlSession.P("@id", jobId));
            var fail = total - ok;
            // 部分失败的口径两处不一致：14.4 写“Status=2 但 Fail_Count>0”，17.8 写“部分失败=3”。
            // 这里取 14.4：只要有成功的终端就记 2，失败台数与原因写进 Message 与明细，
            // 页面据此显示“3 台成功、1 台失败”。若现场要求把整体判为失败，改这一行即可，不影响明细。
            var status = fail == 0 ? 2 : (ok > 0 ? 2 : 3);
            var message = fail == 0
                ? string.Format(CultureInfo.InvariantCulture, "{0} 台成功", ok)
                : string.Format(CultureInfo.InvariantCulture, "{0} 台成功、{1} 台失败", ok, fail);

            db.Exec(@"UPDATE dbo.BS_MaintJob SET Status = @st, Progress = 100, Finish_Time = GETDATE(), Message = @msg WHERE Job_ID = @id",
                SqlSession.P("@st", status),
                SqlSession.P("@msg", ConsumeRules.Cut(message, 1000)),
                SqlSession.P("@id", jobId));
        }
    }

    /// <summary>
    /// 提交消费缓存：四个存储过程在同一事务内执行，任一失败整体回滚（文档 14.4 / 14.7）。
    /// XF_CollectLog 的日志是过程副产物，不参与回滚。
    /// </summary>
    public static class ConsumeCacheUpload
    {
        public static (bool ok, string message, int[] affected) Run(SqlSession db)
        {
            var affected = new int[4];
            db.Begin();
            try
            {
                affected[0] = db.Exec("EXEC dbo.XF_pd_UploadConsumeCache");
                affected[1] = db.Exec("EXEC dbo.XF_pd_CleanupRepeatConsume");
                affected[2] = db.Exec("EXEC dbo.XF_pd_CleanupFakeConsume");
                affected[3] = db.Exec("EXEC dbo.XF_pd_ConsumeMatchingAll");
                db.Commit();
                var text = string.Join("，", new[]
                {
                    "写入 " + Math.Max(affected[0], 0).ToString(CultureInfo.InvariantCulture) + " 条",
                    "清重复 " + Math.Max(affected[1], 0).ToString(CultureInfo.InvariantCulture) + " 条",
                    "清伪记录 " + Math.Max(affected[2], 0).ToString(CultureInfo.InvariantCulture) + " 条",
                    "假写卡匹配 " + Math.Max(affected[3], 0).ToString(CultureInfo.InvariantCulture) + " 条",
                });
                return (true, "消费缓存已提交：" + text, affected);
            }
            catch (Exception ex)
            {
                db.Rollback();
                return (false, "提交失败已回滚，终端记录仍在缓存中：" + ex.Message, affected);
            }
        }
    }

    /// <summary>
    /// 实时消费日志（XF_CollectLog）：保留窗口 + 游标增量读取。
    /// 保留分钟数取配置 MocState.LogKeepMinutes，默认 15；CS 原为固定 0.01 天（约 14 分钟）。
    /// </summary>
    public static class ConsumeCollectLog
    {
        public const int DefaultKeepMinutes = 15;

        public static int KeepMinutes(SqlSession db)
        {
            var value = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'MocState.LogKeepMinutes'") as string;
            int minutes;
            if (int.TryParse(ConsumeRules.Trim(value), out minutes) && minutes >= 1 && minutes <= 1440) return minutes;
            return DefaultKeepMinutes;
        }

        public static int Cleanup(SqlSession db, int keepMinutes)
        {
            return db.Exec("DELETE FROM dbo.XF_CollectLog WHERE Log_DateTime < DATEADD(minute, -@m, GETDATE())",
                SqlSession.P("@m", keepMinutes));
        }

        public static List<ConsumeCollectLogRow> Read(SqlSession db, int afterId, int limit)
        {
            return db.Query<ConsumeCollectLogRow>(@"
SELECT TOP (@n) Id_Key AS idKey, Log_DateTime AS logTime, Log_Msg AS message
  FROM dbo.XF_CollectLog
 WHERE Id_Key > @after
 ORDER BY Id_Key", SqlSession.P("@n", limit), SqlSession.P("@after", afterId));
        }
    }

    public class ConsumeJobItemRow
    {
        public long itemId { get; set; }
        public string mocNo { get; set; }
        public int status { get; set; }
    }

    public class ConsumeCollectLogRow
    {
        public int idKey { get; set; }
        public DateTime? logTime { get; set; }
        public string message { get; set; }
    }
}
