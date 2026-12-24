using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤机设置：仅读写 ST_MOC(System_No='KQ')，不触碰消费/门禁等其他子系统设备，读路径不写在线状态。</summary>
    public static class AttendanceTerminals
    {
        public const string LockMocNo = "KQ.MOC.No";
        private static readonly Regex Digits = new Regex(@"^\d+$", RegexOptions.Compiled);

        private class TerminalRow
        {
            public string MocNo { get; set; }
            public string MocName { get; set; }
            public string AreaNo { get; set; }
            public int MocType { get; set; }
            public int UseType { get; set; }
            public string IpAddr { get; set; }
            public string Addr485 { get; set; }
            public string ComNo { get; set; }
            public string Telphone { get; set; }
            public bool UseKqServer { get; set; }
            public string MocModel { get; set; }
            public string MocSn { get; set; }
            public int? LimitDeal { get; set; }
            public int? CommStatus { get; set; }
            public string CommContent { get; set; }
            public int? DownloadStatus { get; set; }
            public DateTime? DownloadTime { get; set; }
            public DateTime? LastCommTime { get; set; }
            public string Remark { get; set; }
        }

        private static string IdentifyText(int mocType)
        {
            var id = (mocType - 1) / 3;
            return id == 2 ? "人脸" : id == 1 ? "指纹/掌纹" : "刷卡(IC/ID)";
        }

        private static string CommText(int mocType)
        {
            var c = (mocType - 1) % 3;
            return c == 0 ? "IP" : c == 1 ? "COM" : "U盘";
        }

        private static object ToDto(TerminalRow t)
        {
            var status = t.CommStatus == 1 ? "online" : t.CommStatus == 0 ? "offline" : "unknown";
            var statusText = status == "online" ? "在线" : status == "offline" ? "离线" : "未通讯";
            DateTime? lastComm = t.DownloadTime.HasValue ? t.DownloadTime : t.LastCommTime;
            return new
            {
                mocNo = t.MocNo,
                mocName = t.MocName,
                systemNo = "KQ",
                areaNo = t.AreaNo,
                kqMocType = t.MocType,
                mocType = t.MocType,
                identifyType = (t.MocType - 1) / 3,
                commType = (t.MocType - 1) % 3,
                identifyText = IdentifyText(t.MocType),
                commText = CommText(t.MocType),
                mocTypeText = IdentifyText(t.MocType) + "·" + CommText(t.MocType),
                kqUseType = t.UseType,
                useTypeText = t.UseType == 10 ? "上班或下班考勤" : t.UseType == 11 ? "上班考勤" : t.UseType == 12 ? "下班考勤" : "用途" + t.UseType,
                ipAddr = t.IpAddr,
                addr485 = t.Addr485,
                comNo = t.ComNo,
                telphone = t.Telphone,
                useKqServer = t.UseKqServer,
                useKqServerText = t.UseKqServer ? "考勤服务端采集" : "BS/CS主动下载",
                mocModel = t.MocModel,
                mocSn = t.MocSn,
                isSpecialModel = IsSpecialModel(t.MocModel),
                limitDeal = t.LimitDeal ?? 0,
                commStatus = t.CommStatus,
                onlineStatus = status,
                onlineStatusText = statusText,
                commContent = t.CommContent,
                downloadStatus = t.DownloadStatus,
                downloadTime = t.DownloadTime.HasValue ? t.DownloadTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null,
                lastCommTime = lastComm.HasValue ? lastComm.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null,
                remark = t.Remark,
            };
        }

        private static bool IsSpecialModel(string model)
        {
            var m = (model ?? string.Empty).Trim();
            return string.Equals(m, "F8815", StringComparison.OrdinalIgnoreCase) || string.Equals(m, "P8826", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAllowedModel(string model)
        {
            var m = (model ?? string.Empty).Trim();
            if (m.Length == 0) return true;
            return string.Equals(m, "F8812", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "F8813", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "F8815", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "P8826", StringComparison.OrdinalIgnoreCase);
        }

        private static TerminalRow Map(Dictionary<string, object> r)
        {
            return new TerminalRow
            {
                MocNo = Att.Str(r["MOC_No"]),
                MocName = Att.Str(r["MOC_Name"]),
                AreaNo = r["Area_No"] == null ? null : Att.Str(r["Area_No"]),
                MocType = Att.Int(r["KQ_MocType"], 1),
                UseType = r["KQ_UseType"] == null ? 10 : Att.Int(r["KQ_UseType"], 10),
                IpAddr = r["IP_Addr"] == null ? null : Att.Str(r["IP_Addr"]),
                Addr485 = r["Addr485"] == null ? null : Att.Str(r["Addr485"]),
                ComNo = r["COM_No"] == null ? null : Att.Str(r["COM_No"]),
                Telphone = r["Telphone"] == null ? null : Att.Str(r["Telphone"]),
                UseKqServer = Att.Bool(r["Use_KQServer"], false),
                MocModel = r["moc_model"] == null ? null : Att.Str(r["moc_model"]),
                MocSn = r["moc_sn"] == null ? null : Att.Str(r["moc_sn"]),
                LimitDeal = Att.NInt(r["Limit_Deal"]),
                CommStatus = Att.NInt(r["Comm_Status"]),
                CommContent = r["Comm_Content"] == null ? null : Att.Str(r["Comm_Content"]),
                DownloadStatus = Att.NInt(r["Download_Status"]),
                DownloadTime = r["Download_Time"] == null ? (DateTime?)null : Convert.ToDateTime(r["Download_Time"]),
                LastCommTime = r["name_down_time"] == null ? (DateTime?)null : Convert.ToDateTime(r["name_down_time"]),
                Remark = r["Remark"] == null ? null : Att.Str(r["Remark"]),
            };
        }

        private const string SelectColumns = @"
MOC_No, MOC_Name, Area_No, KQ_MocType, KQ_UseType, IP_Addr, Addr485, COM_No, Telphone, Use_KQServer, moc_model, moc_sn, Limit_Deal,
Comm_Status, Comm_Content, Download_Status, Download_Time, name_down_time, Remark";

        private static TerminalRow LoadOne(SqlSession db, string mocNo)
        {
            var r = db.QuerySingleRow("SELECT " + SelectColumns + " FROM dbo.ST_MOC WHERE System_No='KQ' AND MOC_No=@no", SqlSession.P("@no", mocNo));
            return r == null ? null : Map(r);
        }

        public static AttResult List(string keyword, int? mocType, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var all = db.QueryRows("SELECT " + SelectColumns + " FROM dbo.ST_MOC WHERE System_No='KQ' ORDER BY MOC_No").Select(Map).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                if (kw.Length > 0)
                    all = all.Where(t => (t.MocNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (t.MocName ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (t.IpAddr ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (t.MocModel ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (mocType.HasValue) all = all.Where(t => t.MocType == mocType.Value).ToList();
                var items = all.Skip((page - 1) * pageSize).Take(pageSize).Select(ToDto).ToList();
                return AttResult.Success(new
                {
                    items = items,
                    total = all.Count,
                    page = page,
                    pageSize = pageSize,
                    onlineCount = all.Count(t => t.CommStatus == 1),
                    offlineCount = all.Count(t => t.CommStatus == 0),
                });
            }
        }

        private static bool TryParseIp(string ip, out string normalized, out string error)
        {
            normalized = null; error = null;
            var s = (ip ?? string.Empty).Trim();
            var parts = s.Split('.');
            if (parts.Length != 4) { error = "IP 地址格式非法，应为 4 段（如 192.168.1.10）"; return false; }
            for (var i = 0; i < 4; i++)
            {
                if (!Digits.IsMatch(parts[i])) { error = "IP 地址格式非法，每段必须为 0–255 的数字"; return false; }
                int n;
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n > 255)
                { error = "IP 地址格式非法，每段必须为 0–255 的数字"; return false; }
                if (i == 0 && n == 0) { error = "IP 地址首段不能为 0"; return false; }
            }
            normalized = string.Join(".", parts.Select(p => Att.Int(p).ToString(CultureInfo.InvariantCulture)));
            return true;
        }

        private class TerminalValidated
        {
            public string MocName { get; set; }
            public int MocType { get; set; }
            public string AreaNo { get; set; }
            public int UseType { get; set; }
            public string IpAddr { get; set; }
            public string Addr485 { get; set; }
            public string ComNo { get; set; }
            public string Telphone { get; set; }
            public bool UseKqServer { get; set; }
            public string MocModel { get; set; }
            public string MocSn { get; set; }
            public int LimitDeal { get; set; }
            public string Remark { get; set; }
        }

        private static AttResult Validate(SqlSession db, AttTerminalRequest req, string excludeMocNo, out TerminalValidated v)
        {
            v = null;
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var name = Att.Trim(req.MocName);
            if (name.Length == 0) return AttResult.Fail(400, "40001", "机器名称不能为空");
            if (Att.DbLen(name) > 20) return AttResult.Fail(400, "40001", "机器名称过长：ST_MOC.MOC_Name 为 varchar(20)，最多 10 个汉字");

            int mocType;
            if (req.MocType.HasValue || req.KqMocType.HasValue) mocType = (req.MocType ?? req.KqMocType).Value;
            else mocType = ((req.IdentifyType ?? 0) * 3 + (req.CommType ?? 0)) + 1;
            if (mocType < 1 || mocType > 9)
                return AttResult.Fail(400, "40001", "考勤机类别/通讯方式组合非法：KQ_MocType 必须为 1–9（刷卡/指纹掌纹/人脸 × IP/COM/U盘）");
            var idType = (mocType - 1) / 3;
            var commType = (mocType - 1) % 3;

            var useType = req.KqUseType ?? req.UseType ?? 10;
            if (useType != 10 && useType != 11 && useType != 12) return AttResult.Fail(400, "40001", "用途类别仅允许 10 上班或下班考勤 / 11 上班考勤 / 12 下班考勤");

            var ip = Att.Trim(req.IpAddr);
            var addr485 = Att.Trim(req.Addr485);
            var comNo = Att.Trim(req.ComNo).ToUpperInvariant();
            var tel = Att.Trim(req.Telphone);
            var areaNo = Att.Trim(req.AreaNo);
            var model = Att.Trim(req.MocModel);
            var sn = Att.Trim(req.MocSn);
            var remark = Att.Trim(req.Remark);
            if (Att.DbLen(areaNo) > 12) return AttResult.Fail(400, "40001", "区域编号不能超过 12 字节");
            if (Att.DbLen(model) > 50) return AttResult.Fail(400, "40001", "型号不能超过 50 字节");
            if (!IsAllowedModel(model)) return AttResult.Fail(400, "40001", "型号仅允许 F8812 / F8813 / F8815 / P8826");
            if (Att.DbLen(sn) > 72) return AttResult.Fail(400, "40001", "序列号不能超过 72 字节");
            if (Att.DbLen(remark) > 50) return AttResult.Fail(400, "40001", "备注不能超过 50 字节");
            if (Att.DbLen(addr485) > 3) return AttResult.Fail(400, "40001", "485 机号最长 3 个字符");
            if (Att.DbLen(comNo) > 6) return AttResult.Fail(400, "40001", "串口名最长 6 个字符");
            if (Att.DbLen(tel) > 35) return AttResult.Fail(400, "40001", "电话/号码最长 35 个字符");

            string ipError;
            if (ip.Length > 0 && !TryParseIp(ip, out ip, out ipError)) return AttResult.Fail(400, Att.CodeTerminal, ipError);

            if (commType == 0)
            {
                // IP：普通 IP(1) / 指纹 IP(4)
                if (ip.Length == 0) return AttResult.Fail(400, Att.CodeTerminal, "IP 通讯方式必须填写 IP 地址");
            }
            else if (commType == 1)
            {
                // COM：普通 COM(2) / 指纹 COM(5)
                if (comNo.Length == 0) return AttResult.Fail(400, Att.CodeTerminal, "COM 通讯方式必须填写串口（如 COM1）");
                if (addr485.Length == 0) return AttResult.Fail(400, Att.CodeTerminal, "COM 通讯方式必须填写 485 机号");
            }
            else
            {
                // U 盘：刷卡(3) 要求 Telphone 与 IP 至少一个；指纹掌纹/人脸 U 盘(6/9) 要求 485 机号
                if (idType == 0)
                {
                    if (tel.Length == 0 && ip.Length == 0) return AttResult.Fail(400, Att.CodeTerminal, "U 盘通讯方式必须填写 Telphone 或 IP 地址（至少一个）");
                }
                else
                {
                    if (addr485.Length == 0) return AttResult.Fail(400, Att.CodeTerminal, "指纹掌纹 / 人脸考勤机必须填写 485 机号");
                }
            }
            if (idType >= 1 && commType == 2 && addr485.Length == 0)
                return AttResult.Fail(400, Att.CodeTerminal, "指纹掌纹 / 人脸考勤机必须填写 485 机号");

            var special = IsSpecialModel(model);
            if (special && sn.Length == 0) return AttResult.Fail(400, "40001", "机型 " + model + " 必须填写设备序列号（moc_sn）");
            var limitDeal = special ? (req.LimitDeal ?? 0) : 0;

            // 查重范围与 CS 一致：System_No='KQ' 内按 KQ_MocType 分组；IP 与 Addr485 分别查重
            if (ip.Length > 0)
            {
                var dupIp = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE System_No='KQ' AND KQ_MocType=@t AND IP_Addr=@ip AND MOC_No<>@no",
                    SqlSession.P("@t", mocType), SqlSession.P("@ip", ip), SqlSession.P("@no", excludeMocNo ?? string.Empty));
                if (dupIp > 0) return AttResult.Fail(409, Att.CodeTerminal, "IP 地址 " + ip + " 已被同机型（" + IdentifyText(mocType) + "·" + CommText(mocType) + "）的考勤机占用");
            }
            if (addr485.Length > 0 && commType == 1)
            {
                var dup485 = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE System_No='KQ' AND KQ_MocType=@t AND Addr485=@a AND MOC_No<>@no",
                    SqlSession.P("@t", mocType), SqlSession.P("@a", addr485), SqlSession.P("@no", excludeMocNo ?? string.Empty));
                if (dup485 > 0) return AttResult.Fail(409, Att.CodeTerminal, "485 机号 " + addr485 + " 已被同机型考勤机占用");
            }

            v = new TerminalValidated
            {
                MocName = name, MocType = mocType, AreaNo = areaNo, UseType = useType,
                IpAddr = ip.Length == 0 ? null : ip, Addr485 = addr485.Length == 0 ? null : addr485,
                ComNo = comNo.Length == 0 ? null : comNo, Telphone = tel.Length == 0 ? null : tel,
                UseKqServer = req.UseKqServer ?? false, MocModel = model.Length == 0 ? null : model,
                MocSn = sn.Length == 0 ? null : sn, LimitDeal = limitDeal, Remark = remark.Length == 0 ? null : remark,
            };
            return null;
        }

        public static AttResult Create(AttTerminalRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                TerminalValidated v;
                var invalid = Validate(db, req, null, out v);
                if (invalid != null) return invalid;
                if (!Att.TryAppLock(db, LockMocNo, 5000))
                    return AttResult.Fail(409, Att.CodeTerminal, "考勤机编号正在被其他操作占用，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var maxNo = db.ScalarInt(@"SELECT ISNULL(MAX(CAST(SUBSTRING(MOC_No,3,4) AS INT)),0)
FROM dbo.ST_MOC WITH (UPDLOCK, HOLDLOCK)
WHERE System_No='KQ' AND MOC_No LIKE 'KQ[0-9][0-9][0-9][0-9]'");
                        if (maxNo >= 9999)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeTerminal, "考勤机机号已用尽（KQ0001–KQ9999，上限 9999 台）");
                        }
                        var mocNo = "KQ" + (maxNo + 1).ToString("0000", CultureInfo.InvariantCulture);
                        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE MOC_No=@no", SqlSession.P("@no", mocNo)) > 0)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeTerminal, "考勤机机号生成冲突，请重试");
                        }
                        db.Exec(@"INSERT INTO dbo.ST_MOC(MOC_No, MOC_Name, System_No, Area_No, KQ_MocType, KQ_UseType, IP_Addr, Addr485, COM_No, Telphone, Use_KQServer, moc_model, moc_sn, Limit_Deal, Comm_Status, Remark)
VALUES (@no, @n, 'KQ', @area, @type, @use, @ip, @a485, @com, @tel, @srv, @model, @sn, @lim, 0, @remark)",
                            SqlSession.P("@no", mocNo), SqlSession.P("@n", v.MocName), SqlSession.P("@area", v.AreaNo.Length == 0 ? (object)DBNull.Value : v.AreaNo),
                            SqlSession.P("@type", v.MocType), SqlSession.P("@use", v.UseType), SqlSession.P("@ip", (object)v.IpAddr ?? DBNull.Value),
                            SqlSession.P("@a485", (object)v.Addr485 ?? DBNull.Value), SqlSession.P("@com", (object)v.ComNo ?? DBNull.Value),
                            SqlSession.P("@tel", (object)v.Telphone ?? DBNull.Value), SqlSession.P("@srv", v.UseKqServer ? 1 : 0),
                            SqlSession.P("@model", (object)v.MocModel ?? DBNull.Value), SqlSession.P("@sn", (object)v.MocSn ?? DBNull.Value),
                            SqlSession.P("@lim", v.LimitDeal), SqlSession.P("@remark", (object)v.Remark ?? DBNull.Value));
                        Att.Audit(db, userNo, "terminal", "create", "ST_MOC", mocNo, null,
                            v.MocName + " type=" + v.MocType + " use=" + v.UseType + " ip=" + (v.IpAddr ?? "") + " model=" + (v.MocModel ?? ""), "新增考勤机");
                        db.Commit();
                        return AttResult.Success(ToDto(LoadOne(db, mocNo)), null, "考勤机已新增，机号 " + mocNo);
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockMocNo);
                }
            }
        }

        public static AttResult Update(string mocNo, AttTerminalRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(mocNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "考勤机不存在或不属于考勤子系统");
                TerminalValidated v;
                var invalid = Validate(db, req, no, out v);
                if (invalid != null) return invalid;
                // Limit_Deal / Use_KQServer 不在 BS 登记页设置：编辑时保留数据库原值，避免前端不传被清零
                v.UseKqServer = current.UseKqServer;
                v.LimitDeal = current.LimitDeal ?? 0;
                if (!Att.TryAppLock(db, LockMocNo, 5000))
                    return AttResult.Fail(409, Att.CodeTerminal, "考勤机档案正在被其他操作修改，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec(@"UPDATE dbo.ST_MOC SET MOC_Name=@n, Area_No=@area, KQ_MocType=@type, KQ_UseType=@use, IP_Addr=@ip, Addr485=@a485,
 COM_No=@com, Telphone=@tel, Use_KQServer=@srv, moc_model=@model, moc_sn=@sn, Limit_Deal=@lim, Remark=@remark
 WHERE System_No='KQ' AND MOC_No=@no",
                            SqlSession.P("@n", v.MocName), SqlSession.P("@area", v.AreaNo.Length == 0 ? (object)DBNull.Value : v.AreaNo),
                            SqlSession.P("@type", v.MocType), SqlSession.P("@use", v.UseType), SqlSession.P("@ip", (object)v.IpAddr ?? DBNull.Value),
                            SqlSession.P("@a485", (object)v.Addr485 ?? DBNull.Value), SqlSession.P("@com", (object)v.ComNo ?? DBNull.Value),
                            SqlSession.P("@tel", (object)v.Telphone ?? DBNull.Value), SqlSession.P("@srv", v.UseKqServer ? 1 : 0),
                            SqlSession.P("@model", (object)v.MocModel ?? DBNull.Value), SqlSession.P("@sn", (object)v.MocSn ?? DBNull.Value),
                            SqlSession.P("@lim", v.LimitDeal), SqlSession.P("@remark", (object)v.Remark ?? DBNull.Value), SqlSession.P("@no", no));
                        if (affected != 1)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeTerminal, "考勤机记录已发生变化，请刷新后重试");
                        }
                        Att.Audit(db, userNo, "terminal", "update", "ST_MOC", no,
                            current.MocName + " type=" + current.MocType + " use=" + current.UseType + " ip=" + (current.IpAddr ?? "") + " model=" + (current.MocModel ?? ""),
                            v.MocName + " type=" + v.MocType + " use=" + v.UseType + " ip=" + (v.IpAddr ?? "") + " model=" + (v.MocModel ?? ""), "修改考勤机档案");
                        db.Commit();
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockMocNo);
                }
                var pendingTask = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_TerminalSyncTask WHERE Status IN ('0','1','PENDING','RUNNING') AND (Source_Table='ST_MOC' AND Source_Key=@no)", SqlSession.P("@no", no));
                return AttResult.Success(ToDto(LoadOne(db, no)), pendingTask > 0 ? "该机号存在未完成下发任务，本次变更将在下次下发时生效" : "档案变更不会自动下发，将在下次下发名单/参数时生效", "考勤机已保存");
            }
        }

        private static Dictionary<string, int> CountUsage(SqlSession db, string mocNo)
        {
            // 现场表实际机号列为 Moc_No；KQ_BrushCard 无机器列，无法按机号统计占用（按 0 计）
            var download = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Download WHERE Moc_No=@no", SqlSession.P("@no", mocNo));
            var downloadHistory = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_DownloadHistory WHERE Moc_No=@no", SqlSession.P("@no", mocNo));
            var brush = 0;
            var tasks = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_TerminalSyncTask WHERE Status IN ('0','1','PENDING','RUNNING') AND (Source_Table='ST_MOC' AND Source_Key=@no)", SqlSession.P("@no", mocNo));
            var jobs = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status IN (0,1,2) AND Params_Json LIKE '%' + @no + '%'", SqlSession.P("@no", mocNo));
            return new Dictionary<string, int>
            {
                { "downloadCount", download }, { "downloadHistoryCount", downloadHistory }, { "brushCardCount", brush },
                { "pendingTaskCount", tasks + jobs },
            };
        }

        public static AttResult Usage(string mocNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(mocNo).ToUpperInvariant();
                if (LoadOne(db, no) == null) return AttResult.Fail(404, "40401", "考勤机不存在或不属于考勤子系统");
                var counts = CountUsage(db, no);
                var total = counts.Values.Sum();
                return AttResult.Success(new
                {
                    mocNo = no,
                    downloadCount = counts["downloadCount"],
                    downloadHistoryCount = counts["downloadHistoryCount"],
                    brushCardCount = counts["brushCardCount"],
                    pendingTaskCount = counts["pendingTaskCount"],
                    totalUsage = total,
                    canDelete = total == 0,
                    message = total > 0 ? "该考勤机存在 " + total + " 条占用（采集记录/刷卡/未完成任务），禁止删除；可清空 IP 并在名称前加“停用-”使其不再被采集" : "无占用，可以删除",
                });
            }
        }

        public static AttResult Delete(string mocNo, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(mocNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "考勤机不存在或不属于考勤子系统");
                db.Begin();
                try
                {
                    // 事务内复核占用，防止检查后硬件服务写入新采集记录
                    var counts = CountUsage(db, no);
                    var total = counts.Values.Sum();
                    if (total > 0)
                    {
                        db.Rollback();
                        return AttResult.Fail(409, Att.CodeTerminal,
                            "考勤机[" + no + " " + current.MocName + "]存在占用：采集记录 " + counts["downloadCount"] + " 条、历史 " + counts["downloadHistoryCount"] + " 条、刷卡 " + counts["brushCardCount"] + " 条、未完成任务 " + counts["pendingTaskCount"] + " 个，禁止删除；建议清空 IP 并在名称前加“停用-”",
                            new
                            {
                                mocNo = no, downloadCount = counts["downloadCount"], downloadHistoryCount = counts["downloadHistoryCount"],
                                brushCardCount = counts["brushCardCount"], pendingTaskCount = counts["pendingTaskCount"], totalUsage = total,
                            });
                    }
                    var affected = db.Exec("DELETE FROM dbo.ST_MOC WHERE System_No='KQ' AND MOC_No=@no", SqlSession.P("@no", no));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return AttResult.Success(new { mocNo = no, message = "记录已不存在" }, null, "记录已不存在");
                    }
                    Att.Audit(db, userNo, "terminal", "delete", "ST_MOC", no, no + " " + current.MocName + " type=" + current.MocType + " ip=" + (current.IpAddr ?? ""), null, "删除考勤机（无占用）");
                    db.Commit();
                    return AttResult.Success(new { mocNo = no, message = "考勤机已删除" }, null, "考勤机已删除");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        public static AttResult Test(string mocNo, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(mocNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "考勤机不存在或不属于考勤子系统");
                if (current.MocType != 1 && current.MocType != 4)
                    return AttResult.Fail(400, "40001", "仅 IP 通讯方式的考勤机支持联通测试（普通 IP / 指纹 IP）");
                Att.Audit(db, userNo, "terminal", "test", "ST_MOC", no, null, null, "联通测试失败：未配置硬件通讯服务");
                return AttResult.Fail(501, "50101", "未配置考勤通讯服务（本模块不直连终端），无法完成联通测试；请由硬件通讯服务提供测试通道后重试");
            }
        }
    }
}
