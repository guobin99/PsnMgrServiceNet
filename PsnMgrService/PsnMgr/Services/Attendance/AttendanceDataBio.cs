using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 生物识别考勤机管理（参照消费端生物识别管理）：ST_MOC(KQ_MocType 4–9) + ST_Fingerprint 模板 + BS_KqBioSyncLog 批次。
    /// 通讯一律经 ConsumeAndSvr（MocService.Resolve(db, null, ...) 取回包通道 + MocCommand FpManager 编码），BS 不直连终端、不删除 ST_Fingerprint。
    /// </summary>
    public static class KqDataBio
    {
        private static object ServiceAddressObj(SqlSession db)
        {
            var err = "";
            var addr = KqDataImport.ResolveService(db, out err);
            var available = false;
            string msg = err;
            if (addr != null && !string.IsNullOrWhiteSpace(addr.host))
                available = KqDataImport.ProbeTcp(addr.host, addr.port, 1000, out msg);
            else if (string.IsNullOrWhiteSpace(msg)) msg = err ?? "未解析到 ConsumeAndSvr 服务地址";
            return new
            {
                host = addr != null ? addr.host : "",
                port = addr != null ? addr.port : 0,
                source = addr != null ? addr.source : "",
                address = addr != null ? addr.host + ":" + addr.port : "",
                available,
                message = available ? "ConsumeAndSvr 服务可达" : ("服务端不可用：" + (msg ?? "无法连接"))
            };
        }

        private static string ServiceAddressSummary(SqlSession db, out bool available, out string addressMessage)
        {
            var err = "";
            var addr = KqDataImport.ResolveService(db, out err);
            available = false; addressMessage = err;
            if (addr == null || string.IsNullOrWhiteSpace(addr.host))
            {
                addressMessage = string.IsNullOrWhiteSpace(addressMessage) ? "未配置 ConsumeAndSvr 服务地址" : addressMessage;
                return "";
            }
            available = KqDataImport.ProbeTcp(addr.host, addr.port, 1500, out addressMessage);
            return addr.host + ":" + addr.port;
        }

        private const string TermCols = @"
 m.MOC_No, m.MOC_Name, m.Area_No, m.KQ_MocType, m.KQ_UseType, m.IP_Addr, m.Comm_Status, m.Download_Status, m.Download_Time, m.Comm_Content,
 e.Is_Enabled, e.Online_Status, e.Last_Heartbeat, e.Fw_Version, e.Face_Capacity, e.Face_Count, e.Sync_Lock, e.Sync_Policy";

        public static AttResult Terminals(string accountHeader, string userNo, string keyword, int? mocType, int? online)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var where = " m.System_No='KQ' AND m.KQ_MocType BETWEEN 4 AND 9 ";
                if (mocType.HasValue && mocType.Value > 0) { where += " AND m.KQ_MocType=@mt"; p["@mt"] = mocType.Value; }
                if (!string.IsNullOrWhiteSpace(keyword)) { where += " AND (m.MOC_No LIKE @kw OR m.MOC_Name LIKE @kw OR m.IP_Addr LIKE @kw)"; p["@kw"] = "%" + keyword.Trim() + "%"; }
                if (online.HasValue) { where += " AND ISNULL(m.Comm_Status,0)=@on"; p["@on"] = online.Value; }

                var defaultCap = KqCommon.ConfigInt(db, "Kq.Bio.DefaultCapacity", 5000);
                var rows = db.QueryRows("SELECT " + TermCols + " FROM dbo.ST_MOC m LEFT JOIN dbo.BS_MocExt e ON e.MOC_No=m.MOC_No WHERE " + where + " ORDER BY m.MOC_No", p);
                var items = rows.Select(r => MapTerminal(db, r, defaultCap, true)).ToList();
                return AttResult.Success(new { items, total = items.Count, serviceAddress = ServiceAddressObj(db) });
            }
        }

        private static object MapTerminal(SqlSession db, Dictionary<string, object> r, int defaultCap, bool withLastBatch)
        {
            var mocNo = Att.Trim(r["MOC_No"]);
            var cap = Att.Int(r["Face_Capacity"], 0); if (cap <= 0) cap = defaultCap;
            var syncLock = Att.Int(r["Sync_Lock"], 0) == 1;
            object lastBatch = null;
            int runningCount = 0;
            if (withLastBatch)
            {
                var lb = db.QueryRows("SELECT TOP 1 * FROM dbo.BS_KqBioSyncLog WHERE MOC_No=@m ORDER BY Log_ID DESC", SqlSession.P("@m", mocNo)).FirstOrDefault();
                if (lb != null) lastBatch = MapLog(db, lb, false);
                runningCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqBioSyncLog WHERE MOC_No=@m AND End_Time IS NULL", SqlSession.P("@m", mocNo));
            }
            var dlTime = r["Download_Time"] is DateTime dt ? dt : (DateTime?)null;
            var recentCsSync = dlTime.HasValue && (DateTime.Now - dlTime.Value).TotalMinutes < 10 && runningCount == 0;
            var commStatus = Att.Int(r["Comm_Status"], 0);
            return new
            {
                mocNo,
                mocName = Att.Trim(r["MOC_Name"]),
                areaNo = Att.Trim(r["Area_No"]),
                kqMocType = Att.Int(r["KQ_MocType"]),
                mocTypeText = MocTypeText(Att.Int(r["KQ_MocType"])),
                kqUseType = Att.Int(r["KQ_UseType"]),
                ipAddr = Att.Trim(r["IP_Addr"]),
                commStatus,
                commStatusText = commStatus == 1 ? "联机" : "脱机",
                downloadStatus = Att.Int(r["Download_Status"], 0),
                downloadTime = KqDataQuery.FormatDt(r["Download_Time"]),
                commContent = Att.Trim(r["Comm_Content"]),
                isEnabled = Att.Int(r["Is_Enabled"], 1) != 0,
                // 联机/脱机统一以 ST_MOC.Comm_Status 为准；BS_MocExt.Online_Status 仅作派生参考，不参与判定
                onlineStatus = Att.Int(r["Online_Status"], 0),
                onlineText = commStatus == 1 ? "联机" : "脱机",
                lastHeartbeat = KqDataQuery.FormatDt(r["Last_Heartbeat"]),
                fwVersion = Att.Trim(r["Fw_Version"]),
                faceCapacity = cap,
                faceCount = Att.Int(r["Face_Count"], 0),
                syncLock,
                syncing = runningCount > 0 || syncLock,
                runningCount,
                recentCsSync,
                csSyncHint = recentCsSync ? "该设备最近 10 分钟有下发活动，请注意与 CS 互踩" : null,
                lastBatch
            };
        }

        public static string MocTypeText(int t)
        {
            switch (t)
            {
                case 4: return "指纹机(USB)";
                case 5: return "指纹机(COM)";
                case 6: return "指纹机(IP)";
                case 7: return "人脸识别机";
                case 8: return "生物识别机8";
                case 9: return "生物识别机9";
                default: return "生物识别机";
            }
        }

        private static string UserTypeText(int t)
        {
            switch (t)
            {
                case 1: return "管理员";
                case 2: return "登记员";
                default: return "用户";
            }
        }

        private static string OpTypeText(int op)
        {
            switch (op)
            {
                case 1: return "上传人员";
                case 2: return "上传模板";
                case 3: return "删除人员";
                case 4: return "下载脱机记录";
                case 5: return "下载员工信息";
                case 6: return "清空终端人员";
                default: return "其它";
            }
        }

        private static object MapLog(SqlSession db, Dictionary<string, object> r, bool withDetailList)
        {
            var endTime = KqDataQuery.FormatDt(r["End_Time"]);
            var running = string.IsNullOrWhiteSpace(endTime);
            var total = Att.Int(r["Person_Total"]);
            var ok = Att.Int(r["Success_Count"]);
            var fail = Att.Int(r["Fail_Count"]);
            int status = running ? 1 : (fail == 0 && ok >= total && total > 0 ? 2 : (ok > 0 ? 3 : (total == 0 && fail == 0 ? 2 : 4)));
            if (running) status = 1;
            string detStr = Att.Trim(r["Result_Detail"]);
            var detObj = KqCommon.JsonParse<Dictionary<string, object>>(detStr, null);
            List<int> personIds = new List<int>();
            if (detObj != null && detObj.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement arr && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var x in arr.EnumerateArray()) if (x.TryGetInt32(out var v)) personIds.Add(v);
            }
            string detailMsg = "";
            if (detObj != null && detObj.ContainsKey("message")) detailMsg = Att.Trim(detObj["message"]);
            return new
            {
                logId = Convert.ToInt64(r["Log_ID"]),
                batchNo = Att.Trim(r["Batch_No"]),
                mocNo = Att.Trim(r["MOC_No"]),
                opType = Att.Int(r["Op_Type"]),
                opTypeText = OpTypeText(Att.Int(r["Op_Type"])),
                personTotal = total,
                successCount = ok,
                failCount = fail,
                startTime = KqDataQuery.FormatDt(r["Start_Time"]),
                endTime,
                status,
                statusText = running ? "执行中" : (status == 2 ? "成功" : (status == 3 ? "部分失败" : "失败")),
                running,
                resultDetail = withDetailList ? detStr : (detStr.Length > 500 ? detStr.Substring(0, 500) + "..." : detStr),
                detailMessage = detailMsg,
                personIds = withDetailList ? personIds : personIds.Take(50).ToList(),
                canRetry = !running && (status == 3 || status == 4 || fail > 0) && Att.Int(r["Op_Type"]) >= 1 && Att.Int(r["Op_Type"]) <= 3,
                @operator = Att.Trim(r["Operator"])
            };
        }

        public static AttResult TerminalDetail(string accountHeader, string userNo, string mocNo)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var defaultCap = KqCommon.ConfigInt(db, "Kq.Bio.DefaultCapacity", 5000);
                var row = db.QueryRows("SELECT " + TermCols + " FROM dbo.ST_MOC m LEFT JOIN dbo.BS_MocExt e ON e.MOC_No=m.MOC_No WHERE m.MOC_No=@m AND m.System_No='KQ' AND m.KQ_MocType BETWEEN 4 AND 9", SqlSession.P("@m", mocNo)).FirstOrDefault();
                if (row == null) return KqCommon.Err(404, "41000", "生物识别考勤机不存在（仅支持 KQ_MocType 4–9）：" + mocNo);
                var logs = db.QueryRows("SELECT TOP 10 * FROM dbo.BS_KqBioSyncLog WHERE MOC_No=@m ORDER BY Log_ID DESC", SqlSession.P("@m", mocNo)).Select(r => MapLog(db, r, true)).ToList();
                return AttResult.Success(new
                {
                    terminal = MapTerminal(db, row, defaultCap, true),
                    logs,
                    recentBatches = logs,
                    serviceAddress = ServiceAddressObj(db),
                    warning = CSWarning(row["Download_Time"])
                });
            }
        }

        private static string CSWarning(object dtObj)
        {
            if (dtObj is DateTime dt && (DateTime.Now - dt).TotalMinutes < 10) return "该设备最近 10 分钟有 CS 下发，下发前请注意覆盖风险";
            return null;
        }

        /* ==================== 人员模板视图 ==================== */

        private const string PersonTplFrom = @"
 FROM dbo.ST_Person p
 LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=p.Person_ID
 LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID
 OUTER APPLY (
   SELECT SUM(CASE WHEN f.FP_Type=10 THEN 1 ELSE 0 END) AS FingerCnt,
          SUM(CASE WHEN f.FP_Type IN (30,130,12) THEN 1 ELSE 0 END) AS FaceCnt,
          SUM(CASE WHEN f.FP_Type=11 THEN 1 ELSE 0 END) AS CardTplCnt,
          SUM(CASE WHEN f.FP_Type<=200 THEN 1 ELSE 0 END) AS EnrollCnt,
          COUNT(1) AS TplCount,
          MAX(f.Update_Time) AS LastUpd
   FROM dbo.ST_Fingerprint f
   WHERE f.Person_Id=p.Person_ID AND ISNULL(f.IS_Del,0)=0 AND ISNULL(f.FP_Type,0)<=200 AND DATALENGTH(f.FP_Data)>0
 ) fp
 OUTER APPLY (SELECT TOP 1 sc.Card_State FROM dbo.ST_Card sc WHERE sc.Person_ID=p.Person_ID ORDER BY sc.Update_Time DESC, sc.Card_NewDate DESC) sc
";

        private static string BuildPersonTplQuery(string baseWhere)
        {
            return @"SELECT q.* FROM (
 SELECT p.Person_ID, p.Person_No, p.Person_Name, p.Dept_ID, ISNULL(dp.Dept_Name,'') AS DeptName, ISNULL(p.Card_No,'') AS CardNo,
   ISNULL(kp.Person_State,0) AS PersonState, ISNULL(kp.Class_No,'') AS ClassNo, ISNULL(kp.Rest_Days,'') AS RestDays,
   ISNULL(fp.FingerCnt,0) AS FingerCnt, ISNULL(fp.FaceCnt,0) AS FaceCnt, ISNULL(fp.CardTplCnt,0) AS CardTplCnt,
   ISNULL(fp.EnrollCnt,0) AS EnrollCnt, ISNULL(fp.TplCount,0) AS TplCount, fp.LastUpd, ISNULL(sc.Card_State,0) AS CardState,
   ISNULL((SELECT TOP 1 f.User_type FROM dbo.ST_Fingerprint f
            WHERE f.Person_Id=p.Person_ID AND ISNULL(f.IS_Del,0)=0 ORDER BY f.ID_KEY), 0) AS UserType" + PersonTplFrom + " WHERE " + baseWhere + ") q";
        }

        public static AttResult Persons(string accountHeader, string userNo, int? deptId, List<int> personIds, string keyword, bool? missingOnly, bool includeLeft, int page, int pageSize, bool onlyPersons = false)
        {
            page = KqDataQuery.ClampPage(page); pageSize = KqDataQuery.ClampPageSize(pageSize, 500);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var innerWhere = " ISNULL(p.Is_Del,0)=0 ";
                var p = new Dictionary<string, object>();
                if (!includeLeft) innerWhere += " AND ISNULL(kp.Person_State,0)=0";
                if (deptId.HasValue && deptId.Value > 0)
                {
                    // 部门过滤含下级子树
                    var subIds = DeptSubtreeIds(db, deptId.Value);
                    if (subIds.Count > 0) innerWhere += " AND p.Dept_ID IN (" + string.Join(",", subIds) + ")";
                    else innerWhere += " AND 1=0";
                }
                if (personIds != null && personIds.Count > 0)
                    innerWhere += " AND p.Person_ID IN (" + string.Join(",", personIds.Where(x => x > 0).Distinct().Take(10000)) + ")";
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    innerWhere += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR ISNULL(p.Card_No,'') LIKE @kw)";
                    p["@kw"] = "%" + keyword.Trim() + "%";
                }

                var qSql = BuildPersonTplQuery(innerWhere);
                var outerFilter = " 1=1 ";
                if (missingOnly.HasValue && missingOnly.Value) outerFilter = " (FingerCnt=0 AND FaceCnt=0) ";
                else if (missingOnly.HasValue && !missingOnly.Value) outerFilter = " (FingerCnt>0 OR FaceCnt>0) ";

                var total = db.ScalarInt("SELECT COUNT(1) FROM (" + qSql + ") t WHERE " + outerFilter, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var rows = db.QueryRows("SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY Person_No, Person_ID) AS _rn, * FROM (" + qSql + ") s WHERE " + outerFilter + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p);
                var items = rows.Select(MapTplRow).ToList();

                // 汇总卡片（不受 missingOnly 过滤影响的总览，方便页面展示缺模板人数）
                var overviewRows = db.QueryRows(qSql, p);
                var hasTpl = overviewRows.Count(r => Att.Int(r["FingerCnt"]) + Att.Int(r["FaceCnt"]) > 0);
                var missing = overviewRows.Count - hasTpl;
                var scopeDepts = KqCommon.ResolveDeptFilter(db, userNo, null, null, out var allowed, out var unrestricted, out _);
                return AttResult.Success(new
                {
                    items,
                    total,
                    page,
                    pageSize,
                    summary = new
                    {
                        persons = overviewRows.Count,
                        hasTemplate = hasTpl,
                        missingTemplate = missing,
                        leftExcluded = includeLeft ? 0 : 1
                    },
                    meta = new { scopeUnrestricted = unrestricted, scopeDepts = scopeDepts }
                });
            }
        }

        public static List<int> DeptSubtreeIds(SqlSession db, int rootDeptId)
        {
            return Att.DeptSubtreeSet(db, new[] { rootDeptId }).ToList();
        }

        public static List<int> DeptSubtreeIdsByList(SqlSession db, List<int> deptIds)
        {
            return Att.DeptSubtreeSet(db, deptIds ?? new List<int>()).ToList();
        }

        private static object MapTplRow(Dictionary<string, object> r)
        {
            var f = Att.Int(r["FingerCnt"]); var fc = Att.Int(r["FaceCnt"]); var ct = Att.Int(r["CardTplCnt"]);
            var cardState = Att.Int(r["CardState"]);
            var userType = Att.Int(r["UserType"]);
            var hasCardNormal = cardState == 0 && Att.Trim(r["CardNo"]).Length > 0;
            var missing = f == 0 && fc == 0;
            var types = new List<string>();
            if (f > 0) types.Add("指纹"); if (fc > 0) types.Add("人脸"); if (ct > 0) types.Add("卡模板");
            return new
            {
                personId = Att.Int(r["Person_ID"]),
                personNo = Att.Trim(r["Person_No"]),
                personName = Att.Trim(r["Person_Name"]),
                deptId = Att.NInt(r["Dept_ID"]),
                deptName = Att.Trim(r["DeptName"]),
                cardNo = Att.Trim(r["CardNo"]),
                cardState,
                cardStateText = cardState == 0 ? "正常" : ("异常(" + cardState + ")"),
                userType,
                userTypeText = UserTypeText(userType),
                hasFinger = f > 0,
                hasFace = fc > 0,
                hasCardTemplate = ct > 0,
                fingerCount = f,
                faceCount = fc,
                cardTemplateCount = ct,
                templateCount = Att.Int(r["TplCount"]),
                enrollCount = Att.Int(r["EnrollCnt"]),
                templateTypes = string.Join("、", types),
                missingTemplate = missing,
                cardNormalNoTemplate = hasCardNormal && missing,
                personState = Att.Int(r["PersonState"]),
                isLeft = Att.Int(r["PersonState"]) != 0,
                classNo = Att.Trim(r["ClassNo"]),
                lastUpdateTime = KqDataQuery.FormatDt(r["LastUpd"])
            };
        }

        /// <summary>解析下发目标人员（含离职/无模板剔除统计）。</summary>
        private static List<Dictionary<string, object>> ResolveTargetPersons(SqlSession db, KqBioSyncRequest req, bool excludeLeft, out int excludedLeft, out int excludedNoTpl, string content)
        {
            excludedLeft = 0; excludedNoTpl = 0;
            var innerWhere = " ISNULL(p.Is_Del,0)=0 ";
            if (req.RetryFromLogId.HasValue && req.RetryFromLogId.Value > 0)
            {
                var lg = db.QueryRows("SELECT MOC_No, Result_Detail FROM dbo.BS_KqBioSyncLog WHERE Log_ID=@lid", SqlSession.P("@lid", req.RetryFromLogId.Value)).FirstOrDefault();
                var det = lg != null ? KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(lg["Result_Detail"]), null) : null;
                var ids = new List<int>();
                if (det != null && det.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement arr)
                    foreach (var x in arr.EnumerateArray()) if (x.TryGetInt32(out var v) && v > 0) ids.Add(v);
                req.PersonIds = ids;
                req.MocNo = string.IsNullOrWhiteSpace(req.MocNo) ? Att.Trim(lg["MOC_No"]) : req.MocNo;
            }
            if (req.PersonIds != null && req.PersonIds.Count > 0)
                innerWhere += " AND p.Person_ID IN (" + string.Join(",", req.PersonIds.Where(x => x > 0).Distinct().Take(10000)) + ")";
            else if (req.DeptId.HasValue && req.DeptId.Value > 0)
            {
                var sub = DeptSubtreeIds(db, req.DeptId.Value);
                if (sub.Count > 0) innerWhere += " AND p.Dept_ID IN (" + string.Join(",", sub) + ")";
                else innerWhere += " AND 1=0";
            }
            else if (req.DeptIds != null && req.DeptIds.Count > 0)
            {
                innerWhere += " AND p.Dept_ID IN (" + string.Join(",", req.DeptIds.Where(x => x > 0).Distinct().Take(2000)) + ")";
            }
            else if (!req.AllPersons && !req.OnlyMissing)
            {
                // 未指定人员/部门范围，且未显式声明 AllPersons（全部在册人员）或 OnlyMissing 时直接返回空，避免误全库下发
                return new List<Dictionary<string, object>>();
            }

            var sql = BuildPersonTplQuery(innerWhere) + " ORDER BY Person_No, Person_ID";
            var all = db.QueryRows(sql);
            // 下发人员信息不要求已采集人脸/指纹模板，也不要求人员编号为数值：
            // 终端上先有人员信息，现场即可在机器上录入人脸/指纹；此处仅做统计提示，不再过滤。
            var result = new List<Dictionary<string, object>>();
            foreach (var r in all)
            {
                var state = Att.Int(r["PersonState"]);
                if (excludeLeft && state != 0) { excludedLeft++; continue; }
                var f = Att.Int(r["FingerCnt"]); var fc = Att.Int(r["FaceCnt"]); var ct = Att.Int(r["CardTplCnt"]);
                if (req.OnlyMissing && !(f == 0 && fc == 0)) continue;
                var hasBio = (f > 0 || fc > 0);
                var hasCardInfo = Att.Trim(r["CardNo"]).Length > 0;
                if (!hasBio && !hasCardInfo && ct == 0) excludedNoTpl++;
                result.Add(r);
            }
            return result;
        }

        private static List<string> ResolveMocList(KqBioSyncRequest req)
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(req.MocNo)) list.Add(req.MocNo.Trim());
            if (req.MocNos != null) foreach (var m in req.MocNos) if (!string.IsNullOrWhiteSpace(m)) list.Add(m.Trim());
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsBioMoc(SqlSession db, string mocNo, out Dictionary<string, object> mocRow)
        {
            mocRow = db.QueryRows("SELECT m.MOC_No, m.MOC_Name, m.KQ_MocType, m.Download_Time, ISNULL(e.Face_Capacity,0) AS Face_Capacity, ISNULL(e.Sync_Lock,0) AS Sync_Lock FROM dbo.ST_MOC m LEFT JOIN dbo.BS_MocExt e ON e.MOC_No=m.MOC_No WHERE m.MOC_No=@m AND m.System_No='KQ' AND m.KQ_MocType BETWEEN 4 AND 9", SqlSession.P("@m", mocNo)).FirstOrDefault();
            return mocRow != null;
        }

        private static bool HasRunningBatch(SqlSession db, string mocNo)
        {
            return db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqBioSyncLog WHERE MOC_No=@m AND End_Time IS NULL", SqlSession.P("@m", mocNo)) > 0;
        }

        public static AttResult SyncPreview(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var mocs = ResolveMocList(req);
                if (mocs.Count == 0 && !string.IsNullOrWhiteSpace(req.MocNo)) mocs.Add(req.MocNo.Trim());
                var targets = ResolveTargetPersons(db, req, !req.IncludeLeft, out var exLeft, out var exNoTpl, req.Content);
                var tIds = targets.Select(t => Att.Int(t["Person_ID"])).ToList();
                var addr = KqDataImport.ResolveService(db, out var addrErr);
                var defaultCap = KqCommon.ConfigInt(db, "Kq.Bio.DefaultCapacity", 5000);

                var perMoc = new List<object>();
                var mocErrors = new List<string>();
                var allCanSync = true;
                foreach (var m in mocs)
                {
                    if (!IsBioMoc(db, m, out var mr)) { mocErrors.Add(m + " 不是有效的生物识别考勤机(KQ_MocType 4–9)"); allCanSync = false; continue; }
                    var cap = Att.Int(mr["Face_Capacity"]); if (cap <= 0) cap = defaultCap;
                    var prevLog = db.QueryRows("SELECT TOP 1 Result_Detail FROM dbo.BS_KqBioSyncLog WHERE MOC_No=@m AND Op_Type IN (1,2) AND End_Time IS NOT NULL AND Success_Count>0 ORDER BY Log_ID DESC", SqlSession.P("@m", m)).FirstOrDefault();
                    var prevIds = new HashSet<int>();
                    if (prevLog != null)
                    {
                        var pd = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(prevLog["Result_Detail"]), null);
                        if (pd != null && pd.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement arr)
                            foreach (var x in arr.EnumerateArray()) if (x.TryGetInt32(out var v)) prevIds.Add(v);
                    }
                    var updateCount = tIds.Count(prevIds.Contains);
                    var running = HasRunningBatch(db, m);
                    var overCap = tIds.Count > cap;
                    var canSyncOne = tIds.Count > 0 && !overCap && !running;
                    if (!canSyncOne) allCanSync = false;
                    perMoc.Add(new
                    {
                        mocNo = m,
                        mocName = Att.Trim(mr["MOC_Name"]),
                        capacity = cap,
                        newCount = tIds.Count - updateCount,
                        updateCount,
                        deleteCount = 0,
                        overCapacity = overCap,
                        running,
                        canSync = canSyncOne,
                        recentCsSyncWarning = CSWarning(mr["Download_Time"])
                    });
                }
                return AttResult.Success(new
                {
                    personCount = tIds.Count,
                    targetCount = tIds.Count,
                    excludedLeft = exLeft,
                    excludedNoTemplate = exNoTpl,
                    noTemplateCount = exNoTpl,
                    deleteCount = 0,
                    personIds = tIds,
                    mocs = perMoc,
                    serviceAddress = new { host = addr != null ? addr.host : "", port = addr != null ? addr.port : 0, address = addr != null ? addr.host + ":" + addr.port : "", source = addr != null ? addr.source : "" },
                    serviceReachable = addr != null && KqDataImport.ProbeTcp(addr.host, addr.port, 1000, out addrErr),
                    canSubmit = tIds.Count > 0 && perMoc.Count > 0 && allCanSync,
                    errors = mocErrors,
                    warning = tIds.Count == 0 ? "下发人员为空（41012）：请检查人员范围或勾选其他人员" : (mocErrors.Count > 0 ? string.Join("；", mocErrors) : null)
                });
            }
        }

        private static string MakeBatchNo(string mocNo)
        {
            var safeMoc = new string((mocNo ?? "").Where(c => char.IsLetterOrDigit(c)).ToArray());
            if (safeMoc.Length > 8) safeMoc = safeMoc.Substring(0, 8);
            return "KQB" + DateTime.Now.ToString("MMddHHmmss", CultureInfo.InvariantCulture) + safeMoc + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
        }

        public static AttResult Sync(string accountHeader, string userNo, KqBioSyncRequest req, string routeMocNo)
        {
            var mocNo = string.IsNullOrWhiteSpace(routeMocNo) ? (req != null ? req.MocNo : "") : routeMocNo;
            if (string.IsNullOrWhiteSpace(mocNo)) return KqCommon.Err(400, "41000", "未指定设备机号 mocNo");
            req = req ?? new KqBioSyncRequest();
            req.MocNo = mocNo.Trim();
            var list = StartSyncBatch(accountHeader, userNo, req, new List<string> { mocNo.Trim() });
            return list;
        }

        public static AttResult BatchSync(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            var mocs = ResolveMocList(req ?? new KqBioSyncRequest());
            if (mocs.Count == 0) return KqCommon.Err(400, "41000", "批量下发须至少选择一台生物识别考勤机");
            return StartSyncBatch(accountHeader, userNo, req, mocs);
        }

        private static AttResult StartSyncBatch(string accountHeader, string userNo, KqBioSyncRequest req, List<string> mocs)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                if (mocs.Count == 1)
                {
                    var r = TryStartOne(db, userNo, ctx.AccountCode, mocs[0], req, out var detail);
                    if (!r.Ok) return r;
                    // 单台也返回与批量一致的 results 逐台结果结构：前端统一按 results 展示结果并据此轮询批次进度
                    // （此前单台直接返回批次明细，无 results，页面误报「没有可执行的终端」且不跟踪进度）；
                    // 同时保留原顶层 batchNo/logId/personTotal 等字段，兼容直接读取单机响应的调用方。
                    var d = detail ?? r.Data;
                    var batchNoVal = DataProp(d, "batchNo");
                    var msgText = "批次已创建并提交 ConsumeAndSvr 下发通道";
                    return AttResult.Success(new
                    {
                        total = 1,
                        successDevices = 1,
                        failDevices = 0,
                        results = new List<object>
                        {
                            new
                            {
                                mocNo = mocs[0],
                                success = true,
                                running = true,
                                code = r.Code,
                                batchNo = batchNoVal,
                                logId = DataProp(d, "logId"),
                                personTotal = DataProp(d, "personTotal"),
                                message = DataProp(d, "message") ?? msgText,
                                data = d
                            }
                        },
                        mocNo = mocs[0],
                        batchNo = batchNoVal,
                        logId = DataProp(d, "logId"),
                        personTotal = DataProp(d, "personTotal"),
                        opType = DataProp(d, "opType"),
                        excludedLeft = DataProp(d, "excludedLeft"),
                        excludedNoTemplate = DataProp(d, "excludedNoTemplate"),
                        recentCsSyncWarning = DataProp(d, "recentCsSyncWarning"),
                        status = 1,
                        statusText = "执行中",
                        message = msgText
                    }, r.Warning);
                }
                // 批量下发：逐台尝试，一台失败不影响其它台，返回每台结果
                var results = new List<object>();
                foreach (var m in mocs)
                {
                    var rr = TryStartOne(db, userNo, ctx.AccountCode, m, req, out var detail);
                    var ok = rr.Ok;
                    results.Add(new { mocNo = m, success = ok, code = rr.Code, message = rr.Message, data = detail ?? rr.Data });
                }
                var okCount = 0;
                foreach (var item in results) if ((bool)item.GetType().GetProperty("success").GetValue(item, null)) okCount++;
                return AttResult.Success(new { total = mocs.Count, successDevices = okCount, failDevices = mocs.Count - okCount, results }, okCount < mocs.Count ? "部分设备下发未启动，请查看逐台结果" : "全部设备批次已创建");
            }
        }

        private static object DataProp(object data, string name)
        {
            return data == null ? null : data.GetType().GetProperty(name)?.GetValue(data, null);
        }

        private static AttResult TryStartOne(SqlSession db, string userNo, string accountCode, string mocNo, KqBioSyncRequest req, out object data)
        {
            data = null;
            if (!IsBioMoc(db, mocNo, out var mr))
                return KqCommon.Err(404, "41000", "生物识别考勤机不存在：" + mocNo);
            var content = string.IsNullOrWhiteSpace(req.Content) ? "all" : req.Content;
            var opType = req.OpType.GetValueOrDefault(0);
            if (opType <= 0 || opType > 2) opType = content == "template" ? 2 : 1;

            var targets = ResolveTargetPersons(db, req, !req.IncludeLeft, out var exLeft, out var exNoTpl, content);
            var personIds = targets.Select(t => Att.Int(t["Person_ID"])).Where(x => x > 0).ToList();
            if (personIds.Count == 0)
                return KqCommon.Err(400, "41012", "下发人员为空，请检查人员范围或勾选其他人员", new { excludedNoTemplate = exNoTpl, excludedLeft = exLeft });

            var defaultCap = KqCommon.ConfigInt(db, "Kq.Bio.DefaultCapacity", 5000);
            var cap = Att.Int(mr["Face_Capacity"]); if (cap <= 0) cap = defaultCap;
            if (personIds.Count > cap)
                return KqCommon.Err(409, "41017", "下发人数（" + personIds.Count + "）超出设备容量（" + cap + "），请分批下发或先清空设备", new { personCount = personIds.Count, capacity = cap });

            if (HasRunningBatch(db, mocNo) || Att.Int(mr["Sync_Lock"]) == 1)
                return KqCommon.Err(409, "41016", "设备[" + mocNo + "]正在下发，请等当前批次结束后再试");

            // 先写批次记录（含不可达失败留痕）
            var batchNo = MakeBatchNo(mocNo);
            var availAddr = ServiceAddressSummary(db, out var available, out var addrMsg);
            var det = KqCommon.Json(new { personIds, content, opType, increment = req.Increment, excludedLeft = exLeft, excludedNoTemplate = exNoTpl, message = available ? "已提交 ConsumeAndSvr" : addrMsg });
            long logId;
            using (var wdb = KqCommon.OpenDb())
            {
                logId = Convert.ToInt64(wdb.Scalar(@"INSERT INTO dbo.BS_KqBioSyncLog(MOC_No, Batch_No, Op_Type, Person_Total, Success_Count, Fail_Count, Start_Time, End_Time, Result_Detail, Operator)
OUTPUT INSERTED.Log_ID VALUES (@m,@bn,@op,@tot,0,0,GETDATE(),CASE WHEN @av=1 THEN NULL ELSE GETDATE() END,@det,@usr)",
                    SqlSession.P("@m", mocNo), SqlSession.P("@bn", batchNo), SqlSession.P("@op", opType),
                    SqlSession.P("@tot", personIds.Count), SqlSession.P("@av", available ? 1 : 0),
                    SqlSession.P("@det", det), SqlSession.P("@usr", KqCommon.TrimTo(userNo, 50))));
            }

            if (!available)
            {
                using (var wdb = KqCommon.OpenDb())
                    wdb.Exec("UPDATE dbo.BS_KqBioSyncLog SET Success_Count=0, Fail_Count=@fc, Result_Detail=@dt WHERE Log_ID=@id",
                        SqlSession.P("@fc", personIds.Count), SqlSession.P("@dt", KqCommon.Json(new { personIds, message = "ConsumeAndSvr 服务不可用（" + addrMsg + "）", serviceAddress = availAddr })), SqlSession.P("@id", logId));
                Att.Audit(db, userNo, "data", "bio-sync-fail", "BS_KqBioSyncLog", batchNo, null, addrMsg, "生物识别下发失败：服务端不可用");
                return KqCommon.Err(503, "41005", "ConsumeAndSvr 服务端不可用（" + addrMsg + "），批次已保留为失败，请检查 5501 服务", new { batchNo, logId, personTotal = personIds.Count });
            }

            // 抢同步锁（非必须成功，由后台批次执行兜底；并发由运行中批次检查阻断）
            try { db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock=1 WHERE MOC_No=@m", SqlSession.P("@m", mocNo)); } catch { }

            var actionName = "PushList";
            var capturedAction = actionName;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => ExecuteBioBatch(logId, capturedAction));

            data = new
            {
                batchNo,
                logId,
                mocNo,
                personTotal = personIds.Count,
                opType,
                excludedLeft = exLeft,
                excludedNoTemplate = exNoTpl,
                status = 1,
                statusText = "执行中",
                recentCsSyncWarning = CSWarning(mr["Download_Time"]),
                message = "批次已创建并提交 ConsumeAndSvr 下发通道"
            };
            Att.Audit(db, userNo, "data", "bio-sync", mocNo, batchNo, null, KqCommon.Json(new { personCount = personIds.Count, opType, content }), "创建生物识别下发批次");
            return AttResult.Success(data, string.IsNullOrEmpty(CSWarning(mr["Download_Time"])) ? null : CSWarning(mr["Download_Time"]));
        }

        private static void ExecuteBioBatch(long logId, string actionName)
        {
            using (var db = KqCommon.OpenDb())
            {
                long readbackBeforeId = 0;
                try
                {
                    var log = db.QueryRows("SELECT * FROM dbo.BS_KqBioSyncLog WHERE Log_ID=@id", SqlSession.P("@id", logId)).FirstOrDefault();
                    if (log == null) return;
                    var mocNo = Att.Trim(log["MOC_No"]);
                    var opType = Att.Int(log["Op_Type"]);
                    var det = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(log["Result_Detail"]), new Dictionary<string, object>());
                    List<int> personIds = new List<int>();
                    if (det != null && det.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement arr)
                        foreach (var x in arr.EnumerateArray()) if (x.TryGetInt32(out var v)) personIds.Add(v);
                    string content = det != null && det.ContainsKey("content") ? Att.Trim(det["content"]) : "all";
                    bool increment = det != null && det.ContainsKey("increment") &&
                        string.Equals(Att.Trim(det["increment"]), "true", StringComparison.OrdinalIgnoreCase);

                    var addr = KqDataImport.ResolveService(db, out var rerr);
                    if (addr == null) throw new InvalidOperationException("ConsumeAndSvr 地址解析失败：" + rerr);

                    int success = 0, fail = 0;
                    var failures = new List<object>();
                    string msgSummary = "";
                    int totalForCount = personIds.Count;

                    if (opType == 4)
                    {
                        // 下载脱机记录：记录调用前后 KQ_Download 增量
                        readbackBeforeId = Convert.ToInt64(db.Scalar("SELECT ISNULL(MAX(ID_KEY),0) FROM dbo.KQ_Download") ?? 0L);
                        var rbTimeout = KqCommon.ConfigInt(db, "Kq.Bio.ReadbackTimeoutSec", 180);
                        var rb = MocCommand.Send(addr, "CollectOffline", mocNo, false, null, "FpManager", rbTimeout, "");
                        var addedRows = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Download WHERE ID_KEY>@bid", SqlSession.P("@bid", readbackBeforeId));
                        success = rb.ok ? addedRows : 0;
                        fail = rb.ok ? 0 : 1;
                        totalForCount = rb.ok ? addedRows : 1;
                        msgSummary = rb.ok ? ("采集完成，新增入库 " + addedRows + " 行（服务端：" + rb.message + "）；请前往考勤数据导入与整理执行整理") : ("下载脱机记录失败：" + rb.message);
                        var newDet = new Dictionary<string, object>
                        {
                            ["message"] = msgSummary,
                            ["readbackInserted"] = addedRows,
                            ["serviceMessage"] = rb.message,
                            ["elapsedMs"] = rb.elapsedMs
                        };
                        db.Exec("UPDATE dbo.BS_KqBioSyncLog SET Person_Total=@tot, Success_Count=@sc, Fail_Count=@fc, End_Time=GETDATE(), Result_Detail=@dt WHERE Log_ID=@id",
                            SqlSession.P("@tot", totalForCount), SqlSession.P("@sc", success), SqlSession.P("@fc", fail), SqlSession.P("@dt", KqCommon.Json(newDet)), SqlSession.P("@id", logId));
                    }
                    else if (opType == 5 || opType == 6)
                    {
                        // 下载员工信息 / 清空终端人员
                        var idsStr = string.Join(",", personIds);
                        var act = opType == 5 ? "DownloadPerson" : "ClearPerson";
                        var rb = MocCommand.Send(addr, act, mocNo, false, null, "FpManager", 600, opType == 5 ? idsStr : "");
                        success = rb.ok ? 1 : 0;
                        fail = rb.ok ? 0 : 1;
                        totalForCount = 1;
                        msgSummary = (opType == 5 ? "下载员工信息" : "清空终端人员") + (rb.ok ? "成功：" : "失败：") + rb.message;
                        var newDet = new Dictionary<string, object>
                        {
                            ["personIds"] = personIds,
                            ["opType"] = opType,
                            ["message"] = msgSummary,
                            ["serviceMessage"] = Att.Cut(rb.message, 400),
                            ["elapsedMs"] = rb.elapsedMs
                        };
                        db.Exec("UPDATE dbo.BS_KqBioSyncLog SET Person_Total=@tot, Success_Count=@sc, Fail_Count=@fc, End_Time=GETDATE(), Result_Detail=@dt WHERE Log_ID=@id",
                            SqlSession.P("@tot", totalForCount), SqlSession.P("@sc", success), SqlSession.P("@fc", fail), SqlSession.P("@dt", KqCommon.Json(newDet)), SqlSession.P("@id", logId));
                    }
                    else
                    {
                        var act = opType == 3 ? "DeletePerson" : actionName;
                        var chunks = new List<List<int>>();
                        var curChunk = new List<int>();
                        var curLen = 0;
                        foreach (var pid in personIds)
                        {
                            var len = pid.ToString(CultureInfo.InvariantCulture).Length + 1;
                            if (curChunk.Count > 0 && curLen + len > 200) { chunks.Add(curChunk); curChunk = new List<int>(); curLen = 0; }
                            curChunk.Add(pid); curLen += len;
                        }
                        if (curChunk.Count > 0) chunks.Add(curChunk);
                        if (chunks.Count == 0) chunks.Add(new List<int>());

                        foreach (var ch in chunks)
                        {
                            var idsStr = string.Join(",", ch);
                            var res = MocCommand.Send(addr, act, mocNo, act == "PushList" && increment, null, "FpManager", 180, idsStr);
                            msgSummary = res.message;
                            if (res.ok) success += ch.Count;
                            else
                            {
                                fail += ch.Count;
                                if (failures.Count < 100) failures.Add(new { personIds = ch, reason = Att.Cut(res.message, 180) });
                            }
                        }

                        var finalDet = new Dictionary<string, object>
                        {
                            ["personIds"] = personIds,
                            ["content"] = content,
                            ["opType"] = opType,
                            ["failures"] = failures,
                            ["message"] = opType == 3 ? ("设备删除指令已执行：成功 " + success + "，失败 " + fail + "（库内模板未删除）") : ("下发完成：成功 " + success + "，失败 " + fail + (string.IsNullOrWhiteSpace(msgSummary) ? "" : ("；" + msgSummary))),
                            ["serviceMessage"] = Att.Cut(msgSummary, 400)
                        };
                        db.Exec("UPDATE dbo.BS_KqBioSyncLog SET Success_Count=@sc, Fail_Count=@fc, End_Time=GETDATE(), Result_Detail=@dt WHERE Log_ID=@id",
                            SqlSession.P("@sc", success), SqlSession.P("@fc", fail), SqlSession.P("@dt", KqCommon.Json(finalDet)), SqlSession.P("@id", logId));
                    }

                    try { db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock=0, Face_Count=CASE WHEN @op=6 AND @sc>0 THEN 0 WHEN @sc>0 AND @op IN (1,2,5) THEN @sc ELSE Face_Count END WHERE MOC_No=@m", SqlSession.P("@sc", success), SqlSession.P("@op", opType), SqlSession.P("@m", mocNo)); } catch { }
                    try { db.Exec("UPDATE dbo.ST_MOC SET Download_Time=GETDATE(), Download_Status=CASE WHEN @ok=1 THEN 1 ELSE Download_Status END WHERE MOC_No=@m", SqlSession.P("@ok", success > 0 || fail == 0 ? 1 : 0), SqlSession.P("@m", mocNo)); } catch { }

                    Att.Audit(db, Att.Trim(log["Operator"]), "data", opType == 3 ? "bio-remove" : (opType == 4 ? "bio-readback" : "bio-sync-done"), mocNo, Att.Trim(log["Batch_No"]), null, msgSummary, "生物识别批次完成");
                }
                catch (Exception ex)
                {
                    try
                    {
                        db.Exec("UPDATE dbo.BS_KqBioSyncLog SET End_Time=GETDATE(), Success_Count=0, Fail_Count=CASE WHEN Person_Total>0 THEN Person_Total ELSE 1 END, Person_Total=CASE WHEN Person_Total>0 THEN Person_Total ELSE 1 END, Result_Detail=@dt WHERE Log_ID=@id",
                            SqlSession.P("@dt", KqCommon.Json(new { error = Att.Cut(ex.Message, 300), message = "执行异常：" + ex.Message })), SqlSession.P("@id", logId));
                        db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock=0 WHERE MOC_No=(SELECT MOC_No FROM dbo.BS_KqBioSyncLog WHERE Log_ID=@id)", SqlSession.P("@id", logId));
                    }
                    catch { }
                }
            }
        }

        /* ==================== 批次日志、回读与设备删除 ==================== */

        public static AttResult Logs(string accountHeader, string mocNo, int? opType, string dateBgn, string dateEnd, int page, int pageSize)
        {
            page = KqDataQuery.ClampPage(page); pageSize = KqDataQuery.ClampPageSize(pageSize, 200);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var where = " 1=1 ";
                if (!string.IsNullOrWhiteSpace(mocNo)) { where += " AND l.MOC_No=@m"; p["@m"] = mocNo.Trim(); }
                if (opType.HasValue && opType.Value > 0) { where += " AND l.Op_Type=@op"; p["@op"] = opType.Value; }
                if (Att.IsDate(dateBgn ?? "", out var d1)) { where += " AND l.Start_Time>=@d1"; p["@d1"] = d1; }
                if (Att.IsDate(dateEnd ?? "", out var d2)) { where += " AND l.Start_Time<DATEADD(day,1,@d2)"; p["@d2"] = d2; }
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqBioSyncLog l WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var items = db.QueryRows(@"SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY l.Log_ID DESC) AS _rn, l.*
 FROM dbo.BS_KqBioSyncLog l WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p).Select(r =>
                {
                    var mapped = MapLog(db, r, true);
                    return mapped;
                }).ToList();
                return AttResult.Success(new { items, total, page, pageSize, serviceAddress = ServiceAddressObj(db) });
            }
        }

        /// <summary>通用设备动作批次：每台建一条 BS_KqBioSyncLog，提交 ConsumeAndSvr 通道异步执行。</summary>
        private static AttResult StartDeviceBatches(string accountHeader, string userNo, KqBioSyncRequest req,
            int opType, string actionName, string label, Dictionary<string, object> detail, bool preservePersonCount)
        {
            req = req ?? new KqBioSyncRequest();
            var mocs = ResolveMocList(req);
            if (mocs.Count == 0) return KqCommon.Err(400, "41000", "请至少选择一台生物识别考勤机");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var addr = KqDataImport.ResolveService(db, out var rerr);
                var available = addr != null && KqDataImport.ProbeTcp(addr.host, addr.port, 1500, out rerr);
                var results = new List<object>();
                foreach (var moc in mocs)
                {
                    if (!IsBioMoc(db, moc, out _))
                    {
                        results.Add(new { mocNo = moc, success = false, message = "生物识别考勤机不存在：" + moc });
                        continue;
                    }
                    if (HasRunningBatch(db, moc))
                    {
                        results.Add(new { mocNo = moc, success = false, message = "设备[" + moc + "]正在下发/采集中，请等待当前批次结束" });
                        continue;
                    }
                    var batchNo = MakeBatchNo(moc);
                    var det = new Dictionary<string, object>(detail ?? new Dictionary<string, object>());
                    det["opType"] = opType;
                    det["message"] = available ? (label + "批次已提交 ConsumeAndSvr") : ("ConsumeAndSvr 不可用：" + rerr);
                    var personTotal = preservePersonCount ? (detail != null && detail.ContainsKey("personIds") && detail["personIds"] is List<int> pl ? pl.Count : 0) : 0;
                    long logId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqBioSyncLog(MOC_No, Batch_No, Op_Type, Person_Total, Success_Count, Fail_Count, Start_Time, End_Time, Result_Detail, Operator)
OUTPUT INSERTED.Log_ID VALUES (@m,@bn,@op,@tot,0,0,GETDATE(),CASE WHEN @av=1 THEN NULL ELSE GETDATE() END,@dt,@usr)",
                        SqlSession.P("@m", moc), SqlSession.P("@bn", batchNo), SqlSession.P("@op", opType), SqlSession.P("@tot", personTotal),
                        SqlSession.P("@av", available ? 1 : 0), SqlSession.P("@dt", KqCommon.Json(det)), SqlSession.P("@usr", KqCommon.TrimTo(userNo, 50))));
                    var data = new { batchNo, logId, mocNo = moc, opType, personTotal, status = 1, statusText = "执行中", message = det["message"] };
                    if (!available)
                    {
                        db.Exec("UPDATE dbo.BS_KqBioSyncLog SET Fail_Count=CASE WHEN Person_Total>0 THEN Person_Total ELSE 1 END, Person_Total=CASE WHEN Person_Total>0 THEN Person_Total ELSE 1 END, Result_Detail=@dt WHERE Log_ID=@id",
                            SqlSession.P("@dt", KqCommon.Json(new { message = "ConsumeAndSvr 服务不可用：" + (rerr ?? "无法连接"), serviceAddress = addr != null ? addr.host + ":" + addr.port : "" })), SqlSession.P("@id", logId));
                        results.Add(new { mocNo = moc, success = false, message = "ConsumeAndSvr 服务不可用：" + (rerr ?? "无法连接"), data });
                        continue;
                    }
                    try { db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock=1 WHERE MOC_No=@m", SqlSession.P("@m", moc)); } catch { }
                    System.Threading.ThreadPool.QueueUserWorkItem(_ => ExecuteBioBatch(logId, actionName));
                    Att.Audit(db, userNo, "data", "bio-" + label, moc, batchNo, null, KqCommon.Json(det), label + "（经 ConsumeAndSvr）");
                    results.Add(new { mocNo = moc, success = true, running = true, batchNo, logId, personTotal, message = "批次已提交：" + batchNo, data });
                }
                var okCount = results.Count(r => (bool)r.GetType().GetProperty("success").GetValue(r, null));
                var first = results.FirstOrDefault(r => (bool)r.GetType().GetProperty("success").GetValue(r, null));
                return AttResult.Success(new
                {
                    total = mocs.Count,
                    successDevices = okCount,
                    failDevices = mocs.Count - okCount,
                    results,
                    mocNo = first != null ? first.GetType().GetProperty("mocNo").GetValue(first, null) : mocs[0],
                    batchNo = first != null ? first.GetType().GetProperty("batchNo").GetValue(first, null) : null,
                    logId = first != null ? first.GetType().GetProperty("logId").GetValue(first, null) : null,
                    status = 1,
                    statusText = "执行中",
                    message = okCount == mocs.Count ? (label + "批次已提交服务端") : ("部分设备未启动，请查看逐台结果")
                }, okCount < mocs.Count ? "部分设备未启动，请查看逐台结果" : null);
            }
        }

        /// <summary>下载脱机记录（ConsumeAndSvr 的「下载脱机记录」按钮，action=4），支持批量勾选设备；结果写 KQ_Download（Data_Flag=0，待整理）。</summary>
        public static AttResult CollectOffline(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            if (!string.IsNullOrWhiteSpace(req.DateBgn) || !string.IsNullOrWhiteSpace(req.DateEnd))
            {
                string dbgn = string.IsNullOrWhiteSpace(req.DateBgn) ? "2000-01-01" : req.DateBgn;
                string dend = string.IsNullOrWhiteSpace(req.DateEnd) ? DateTime.Today.ToString("yyyy-MM-dd") : req.DateEnd;
                if (!KqCommon.CheckDateRange(dbgn, dend, 366, out _, out _, out var msg))
                    return KqCommon.Err(400, "41003", msg);
            }
            var detail = new Dictionary<string, object>
            {
                ["dateBgn"] = req.DateBgn ?? "",
                ["dateEnd"] = req.DateEnd ?? ""
            };
            return StartDeviceBatches(accountHeader, userNo, req, 4, "CollectOffline", "下载脱机记录", detail, false);
        }

        /// <summary>兼容旧「手动回读」路由，与下载脱机记录等价。</summary>
        public static AttResult Readback(string accountHeader, string userNo, KqBioSyncRequest req) => CollectOffline(accountHeader, userNo, req);

        /// <summary>从设备采集人员信息/人脸特征（action=9）。</summary>
        public static AttResult DownloadPersons(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            var ids = (req.PersonIds ?? new List<int>()).Where(x => x > 0).Distinct().ToList();
            var detail = new Dictionary<string, object> { ["personIds"] = ids };
            return StartDeviceBatches(accountHeader, userNo, req, 5, "DownloadPerson", "下载员工信息", detail, true);
        }

        /// <summary>清空终端全部人员（action=8），需逐台输入设备编号二次确认；库内 ST_Fingerprint 不变。</summary>
        public static AttResult ClearPersons(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            var mocs = ResolveMocList(req);
            if (mocs.Count == 0) return KqCommon.Err(400, "41000", "请至少选择一台生物识别考勤机");
            var map = req.ConfirmTextMap ?? new Dictionary<string, string>();
            var missing = mocs.Where(m => !string.Equals((map.ContainsKey(m) ? map[m] : (mocs.Count == 1 ? req.ConfirmText : "") ?? "").Trim(), m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (missing.Count > 0)
                return KqCommon.Err(400, "41013", "请为每台终端输入其机号以确认清空：" + string.Join("、", missing), new { mocs = missing });

            var batchTag = DateTime.Now.ToString("MMddHHmmss", CultureInfo.InvariantCulture) + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
            var manifestName = "bio_clear_" + batchTag + ".csv";
            try
            {
                var rows = mocs.Select(m => new[] { m, userNo, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), "清空设备端人员（库内 ST_Fingerprint 模板保留）" }).ToList();
                File.WriteAllBytes(Path.Combine(KqCommon.FileRoot(), manifestName),
                    KqCommon.CsvBytes(new[] { "设备号", "操作人", "清空时间", "说明" }, rows));
            }
            catch { }

            var res = StartDeviceBatches(accountHeader, userNo, req, 6, "ClearPerson", "清空终端人员",
                new Dictionary<string, object> { ["manifestFile"] = manifestName }, false);
            if (res.Data != null) res.Data = AppendManifest(res.Data, manifestName);
            return res;
        }

        private static object AppendManifest(object data, string manifestName)
        {
            var json = KqCommon.Json(data);
            var dict = KqCommon.JsonParse<Dictionary<string, object>>(json, null);
            if (dict != null) { dict["manifestFile"] = manifestName; dict["downloadUrl"] = "jobs/file/" + manifestName; return dict; }
            return data;
        }

        private static string TokenKey() => KqCommon.Sha256Hex(Environment.MachineName + "|" + AppDomain.CurrentDomain.BaseDirectory + "|KqBioRemoveTokenV1");

        private static string ComputeRemoveToken(string mocNo, List<int> personIds, long expireTicks)
        {
            var sorted = personIds.Distinct().OrderBy(x => x).ToList();
            var payload = mocNo.Trim() + "|" + string.Join(",", sorted) + "|" + expireTicks.ToString(CultureInfo.InvariantCulture);
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(TokenKey())))
            {
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
                return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "." + expireTicks.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static bool VerifyRemoveToken(string token, string mocNo, List<int> personIds)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            var parts = token.Split('.');
            if (parts.Length != 2 || !long.TryParse(parts[1], out var expTicks)) return false;
            if (DateTime.UtcNow.Ticks > expTicks || expTicks - DateTime.UtcNow.Ticks > TimeSpan.FromMinutes(11).Ticks) return false;
            var expect = ComputeRemoveToken(mocNo, personIds, expTicks);
            return string.Equals(expect, token, StringComparison.Ordinal);
        }

        public static AttResult Remove(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.MocNo)) return KqCommon.Err(400, "41000", "删除设备人员须指定设备 mocNo");
            var ids = (req.PersonIds ?? new List<int>()).Where(x => x > 0).Distinct().OrderBy(x => x).ToList();
            if (ids.Count == 0) return KqCommon.Err(400, "41000", "请选择要从设备删除的人员");

            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var mocNo = req.MocNo.Trim();
                if (!IsBioMoc(db, mocNo, out _)) return KqCommon.Err(404, "41000", "生物识别考勤机不存在：" + mocNo);

                var personRows = db.QueryRows("SELECT Person_ID, Person_No, Person_Name, ISNULL(Card_No,'') AS Card_No FROM dbo.ST_Person WHERE Person_ID IN (" + string.Join(",", ids) + ") ORDER BY Person_ID")
                    .Select(r => new { personId = Att.Int(r["Person_ID"]), personNo = Att.Trim(r["Person_No"]), personName = Att.Trim(r["Person_Name"]), cardNo = Att.Trim(r["Card_No"]) }).ToList();
                if (personRows.Count == 0) return KqCommon.Err(400, "41000", "所选人员在库中不存在");

                // 第一次（未带有效令牌）：返回确认令牌与人员名单，不执行删除
                bool tokenMode = !string.IsNullOrWhiteSpace(req.ConfirmToken);
                if (!tokenMode)
                {
                    var expTicks = DateTime.UtcNow.AddMinutes(10).Ticks;
                    var token = ComputeRemoveToken(mocNo, ids, expTicks);
                    return AttResult.Success(new
                    {
                        needConfirm = true,
                        confirmToken = token,
                        expiresAt = DateTime.UtcNow.ToLocalTime().AddMinutes(10).ToString("yyyy-MM-dd HH:mm:ss"),
                        mocNo,
                        personCount = personRows.Count,
                        persons = personRows,
                        confirmNoHint = "请核对删除清单，输入第 1 个人员的人员编号「" + (personRows[0].personNo.Length > 0 ? personRows[0].personNo : personRows[0].personId.ToString()) + "」并回传 confirmToken 执行删除",
                        note = "仅从设备移除人员，绝不删除 ST_Fingerprint 库内模板"
                    });
                }

                if (!VerifyRemoveToken(req.ConfirmToken, mocNo, ids))
                    return KqCommon.Err(409, "41013", "删除确认令牌无效或已过期（10 分钟有效），请重新发起删除确认");

                var first = personRows[0];
                var expectedNo = first.personNo.Length > 0 ? first.personNo : first.personId.ToString(CultureInfo.InvariantCulture);
                if (!string.Equals((req.ConfirmNo ?? "").Trim(), expectedNo, StringComparison.OrdinalIgnoreCase))
                    return KqCommon.Err(400, "41013", "二次确认人员编号不正确，请输入清单第 1 个人员的人员编号（" + personRows.Count + " 人待删除）");

                if (HasRunningBatch(db, mocNo))
                    return KqCommon.Err(409, "41016", "设备正在下发中，请待当前批次结束后再执行删除");

                // 删除前自动导出清单文件
                var batchNo = MakeBatchNo(mocNo);
                string manifestPath = null; string manifestName = "bio_remove_" + batchNo + ".csv";
                try
                {
                    manifestPath = Path.Combine(KqCommon.FileRoot(), manifestName);
                    var rows = personRows.Select(p => new[] { mocNo, p.personNo, p.personName, p.cardNo, p.personId.ToString(CultureInfo.InvariantCulture), userNo, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }).ToList();
                    File.WriteAllBytes(manifestPath, KqCommon.CsvBytes(new[] { "设备号", "人员编号", "姓名", "卡号", "人员ID", "操作人", "删除时间" }, rows));
                }
                catch { }

                var addr = KqDataImport.ResolveService(db, out var rerr);
                var available = addr != null && KqDataImport.ProbeTcp(addr.host, addr.port, 1500, out rerr);
                var det = KqCommon.Json(new { personIds = ids, manifestFile = manifestName, content = "remove", opType = 3, message = available ? "已提交设备删除" : ("服务端不可用：" + rerr) });
                long logId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqBioSyncLog(MOC_No, Batch_No, Op_Type, Person_Total, Success_Count, Fail_Count, Start_Time, End_Time, Result_Detail, Operator)
OUTPUT INSERTED.Log_ID VALUES (@m,@bn,3,@tot,0,0,GETDATE(),CASE WHEN @av=1 THEN NULL ELSE GETDATE() END,@dt,@usr)",
                    SqlSession.P("@m", mocNo), SqlSession.P("@bn", batchNo), SqlSession.P("@tot", ids.Count), SqlSession.P("@av", available ? 1 : 0),
                    SqlSession.P("@dt", det), SqlSession.P("@usr", KqCommon.TrimTo(userNo, 50))));

                if (!available)
                {
                    db.Exec("UPDATE dbo.BS_KqBioSyncLog SET Fail_Count=Person_Total, Result_Detail=@dt WHERE Log_ID=@id",
                        SqlSession.P("@dt", KqCommon.Json(new { personIds = ids, manifestFile = manifestName, message = "服务端不可用，删除批次失败" })), SqlSession.P("@id", logId));
                    return KqCommon.Err(503, "41005", "ConsumeAndSvr 服务端不可用，删除批次已记为失败（库内模板与设备均未变更）", new { batchNo, logId, manifestFile = manifestName });
                }

                try { db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock=1 WHERE MOC_No=@m", SqlSession.P("@m", mocNo)); } catch { }
                System.Threading.ThreadPool.QueueUserWorkItem(_ => ExecuteBioBatch(logId, "DeletePerson"));
                Att.Audit(db, userNo, "data", "bio-remove-confirm", mocNo, batchNo, null,
                    KqCommon.Json(new { personCount = ids.Count, manifestFile = manifestName }), "确认从设备删除人员（不动 ST_Fingerprint）");

                return AttResult.Success(new
                {
                    needConfirm = false,
                    batchNo,
                    logId,
                    mocNo,
                    personTotal = ids.Count,
                    status = 1,
                    statusText = "执行中",
                    manifestFile = manifestName,
                    downloadUrl = "jobs/file/" + manifestName,
                    message = "删除批次已提交设备通道；库内 ST_Fingerprint 模板保持不变"
                });
            }
        }

        public static AttResult DownloadFile(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return KqCommon.Err(400, "41000", "文件名不能为空");
            var safe = Path.GetFileName(fileName);
            if (safe != fileName || (!safe.StartsWith("bio_remove_", StringComparison.OrdinalIgnoreCase) && !safe.StartsWith("bio_clear_", StringComparison.OrdinalIgnoreCase)))
                return KqCommon.Err(403, "40301", "非法文件下载请求");
            return KqCommon.ReadFileResult(KqCommon.SafeFilePath(safe), safe, "text/csv;charset=utf-8");
        }

        /* ==================== 特征注销 / 终端机权限 / 名单下传日志 ==================== */

        private static string InParams(List<string> values, Dictionary<string, object> p, string prefix)
        {
            var names = new List<string>();
            for (int i = 0; i < values.Count; i++)
            {
                var key = prefix + i.ToString(CultureInfo.InvariantCulture);
                p[key] = values[i];
                names.Add("@" + key);
            }
            return string.Join(",", names);
        }

        private static List<string> NormalizeStrings(List<string> values)
        {
            return (values ?? new List<string>()).Select(Att.Trim).Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal).Take(5000).ToList();
        }

        private static List<int> PersonIdsOfNos(SqlSession db, List<string> nos, out List<string> foundNos)
        {
            foundNos = new List<string>();
            if (nos.Count == 0) return new List<int>();
            var p = new Dictionary<string, object>();
            var rows = db.QueryRows("SELECT Person_ID, Person_No FROM dbo.ST_Person WHERE Person_No IN (" + InParams(nos, p, "pn") + ")", p);
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in rows) map[Att.Trim(r["Person_No"])] = Att.Int(r["Person_ID"]);
            var ids = new List<int>();
            foreach (var no in nos) if (map.TryGetValue(no, out var id) && id > 0) { ids.Add(id); foundNos.Add(no); }
            return ids.Distinct().ToList();
        }

        /// <summary>注销员工生物识别信息：库内 ST_Fingerprint.IS_Del=1（排除卡模板 FP_Type=11），并可选同步删除勾选终端特征。</summary>
        public static AttResult Unenroll(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            if (!string.Equals(Att.Trim(req.ConfirmText), "注销", StringComparison.Ordinal))
                return KqCommon.Err(400, "41018", "注销生物识别信息属于危险操作，请输入「注销」两字确认");
            var nos = NormalizeStrings(req.PersonNos);
            var reqIds = (req.PersonIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(5000).ToList();
            if (nos.Count == 0 && reqIds.Count == 0)
                return KqCommon.Err(400, "41000", "请选择需要注销生物识别信息的人员");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var where = nos.Count > 0
                    ? "p.Person_No IN (" + InParams(nos, p, "pn") + ")"
                    : "p.Person_ID IN (" + InParams(reqIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToList(), p, "pi") + ")";
                var affected = db.Exec(@"UPDATE f SET f.IS_Del = 1, f.Update_Time = GETDATE()
  FROM dbo.ST_Fingerprint f
  JOIN dbo.ST_Person p ON p.Person_ID = f.Person_Id
 WHERE " + where + " AND ISNULL(f.IS_Del,0)=0 AND f.FP_Type <> 11", p);

                var foundNos = new List<string>();
                var matchedIds = nos.Count > 0 ? PersonIdsOfNos(db, nos, out foundNos) : reqIds;
                object terminalTasks = null;
                var mocs = ResolveMocList(req);
                if (mocs.Count > 0)
                {
                    var termReq = new KqBioSyncRequest { MocNos = mocs, PersonIds = matchedIds, PersonNos = foundNos };
                    var detail = new Dictionary<string, object>
                    {
                        ["personIds"] = matchedIds,
                        ["opType"] = 3,
                        ["message"] = "注销员工生物识别信息（库内特征已标记删除，同步删除终端特征）"
                    };
                    var batchRes = StartDeviceBatches(accountHeader, userNo, termReq, 3, "DeletePerson", "注销员工生物识别信息", detail, true);
                    terminalTasks = batchRes.Data;
                }
                Att.Audit(db, userNo, "data", "bio-unenroll", null, null, null,
                    KqCommon.Json(new { personNos = nos, personIds = reqIds, affected, mocs }), "注销员工生物识别信息");
                var msg = "已注销 " + affected + " 条特征记录" + (mocs.Count > 0 ? ("，并向 " + mocs.Count + " 台终端发出删除指令") : "（未勾选终端，仅标记库内特征）");
                return AttResult.Success(new { affected, personTotal = nos.Count > 0 ? nos.Count : reqIds.Count, terminalTasks, message = msg });
            }
        }

        /// <summary>批量修改员工终端机权限（0 用户 / 1 管理员 / 2 登记员），写 ST_Fingerprint.User_type，随下次名单下发生效。</summary>
        public static AttResult SetUserType(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            var userType = req.UserType ?? 0;
            if (userType < 0 || userType > 2)
                return KqCommon.Err(400, "41019", "终端机权限只有 0 用户、1 管理员、2 登记员三档");
            var nos = NormalizeStrings(req.PersonNos);
            var ids = (req.PersonIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(5000).ToList();
            if (nos.Count == 0 && ids.Count == 0)
                return KqCommon.Err(400, "41000", "请选择需要修改终端机权限的人员");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object> { ["@t"] = (byte)userType };
                var where = nos.Count > 0
                    ? "p.Person_No IN (" + InParams(nos, p, "pn") + ")"
                    : "p.Person_ID IN (" + InParams(ids.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToList(), p, "pi") + ")";
                var affected = db.Exec(@"UPDATE f SET f.User_type = @t, f.Update_Time = GETDATE()
  FROM dbo.ST_Fingerprint f
  JOIN dbo.ST_Person p ON p.Person_ID = f.Person_Id
 WHERE " + where + " AND ISNULL(f.IS_Del,0)=0", p);
                Att.Audit(db, userNo, "data", "bio-user-type", null, null, null,
                    KqCommon.Json(new { personNos = nos, personIds = ids, userType, affected }), "修改员工终端机权限");
                return AttResult.Success(new
                {
                    affected,
                    personTotal = nos.Count > 0 ? nos.Count : ids.Count,
                    userType,
                    userTypeText = UserTypeText(userType),
                    message = affected == 0
                        ? "所选人员尚未注册任何生物特征，权限未落库；请先采集或上传特征"
                        : ("已修改 " + affected + " 条特征记录的终端机权限为「" + UserTypeText(userType) + "」")
                });
            }
        }

        /// <summary>名单下传日志：直接读取与 CS 共享的 st_moc_upload_name_log（只读，不修改历史行）。</summary>
        public static AttResult NameLogs(string accountHeader, string userNo, string mocNo, string from, int? state,
            string keyword, int page, int pageSize)
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 50 : (pageSize > 200 ? 200 : pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var where = " WHERE m.System_No='KQ'";
                var p = new Dictionary<string, object>();
                if (!string.IsNullOrWhiteSpace(mocNo)) { where += " AND l.moc_no=@moc"; p["@moc"] = Att.Trim(mocNo); }
                if (!string.IsNullOrWhiteSpace(from) && DateTime.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                { where += " AND l.upload_time>=@from"; p["@from"] = dt.Date; }
                if (state.HasValue) { where += " AND l.state=@state"; p["@state"] = state.Value; }
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw)";
                    p["@kw"] = "%" + Att.Trim(keyword) + "%";
                }
                var fromClause = @" FROM dbo.st_moc_upload_name_log l
  LEFT JOIN dbo.ST_Person p ON p.Person_ID=l.person_id
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=p.Dept_ID
  LEFT JOIN dbo.ST_MOC m ON m.MOC_No=l.moc_no";
                var total = db.ScalarInt("SELECT COUNT(1)" + fromClause + where, p);
                var rows = db.QueryRows(@"SELECT l.ID_KEY AS logId, l.moc_no AS mocNo, m.MOC_Name AS mocName,
       l.person_id AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_No AS deptNo, d.Dept_Name AS deptName, l.upload_time AS uploadTime,
       l.state AS state, l.err_msg AS errorMsg" + fromClause + where + @"
 ORDER BY l.ID_KEY DESC", p);
                var items = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(r => (object)new
                {
                    logId = Convert.ToInt64(r["logId"]),
                    mocNo = Att.Trim(r["mocNo"]),
                    mocName = Att.Trim(r["mocName"]),
                    personId = Att.Int(r["personId"]),
                    personNo = Att.Trim(r["personNo"]),
                    personName = Att.Trim(r["personName"]),
                    deptNo = Att.Trim(r["deptNo"]),
                    deptName = Att.Trim(r["deptName"]),
                    uploadTime = KqDataQuery.FormatDt(r["uploadTime"]),
                    state = Att.Int(r["state"]),
                    stateText = NameLogStateText(Att.Int(r["state"])),
                    errorMsg = Att.Trim(r["errorMsg"])
                }).ToList();
                return AttResult.Success(new
                {
                    total,
                    page,
                    pageSize,
                    items,
                    states = new[]
                    {
                        new { value = 1, label = "下传成功" },
                        new { value = -1, label = "下传失败" },
                        new { value = 0, label = "未执行" }
                    },
                    hint = "日志由 ConsumeAndSvr / CS 服务写入，与消费端共享 st_moc_upload_name_log；BS 只读与触发重试，不修改历史行"
                });
            }
        }

        private static string NameLogStateText(int state)
        {
            switch (state)
            {
                case 1: return "下传成功";
                case -1: return "下传失败";
                default: return "未执行";
            }
        }

        /// <summary>名单下传日志重试：按日志行重发对应人员到终端，新日志由服务侧写入。</summary>
        public static AttResult NameRetry(string accountHeader, string userNo, KqBioSyncRequest req)
        {
            req = req ?? new KqBioSyncRequest();
            var logIds = (req.LogIds ?? new List<long>()).Where(x => x > 0).Distinct().Take(500).ToList();
            if (logIds.Count == 0) return KqCommon.Err(400, "41000", "请选择需要重试的名单下传日志");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var rows = db.QueryRows(@"SELECT l.ID_KEY AS logId, l.moc_no AS mocNo, l.person_id AS personId, p.Person_No AS personNo
  FROM dbo.st_moc_upload_name_log l
  LEFT JOIN dbo.ST_Person p ON p.Person_ID=l.person_id
 WHERE l.ID_KEY IN (" + InParams(logIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToList(), p, "lid") + ")", p);
                var groups = rows.Where(r => !string.IsNullOrWhiteSpace(Att.Trim(r["mocNo"])))
                    .GroupBy(r => Att.Trim(r["mocNo"])).ToList();
                var results = new List<object>();
                foreach (var g in groups)
                {
                    var moc = g.Key;
                    if (!IsBioMoc(db, moc, out _))
                    {
                        results.Add(new { mocNo = moc, ok = false, message = "设备不存在或已不是生物识别考勤机" });
                        continue;
                    }
                    var ids = g.Select(r => Att.Int(r["personId"])).Where(x => x > 0).Distinct().ToList();
                    if (ids.Count == 0)
                    {
                        results.Add(new { mocNo = moc, ok = false, message = "日志未关联有效人员" });
                        continue;
                    }
                    var one = StartDeviceBatches(accountHeader, userNo,
                        new KqBioSyncRequest { MocNos = new List<string> { moc }, PersonIds = ids },
                        1, "PushList", "名单下传重试",
                        new Dictionary<string, object> { ["personIds"] = ids, ["retryFromNameLogs"] = logIds }, true);
                    var d = one.Data;
                    results.Add(new
                    {
                        mocNo = moc,
                        ok = one.Ok,
                        batchNo = d != null ? d.GetType().GetProperty("batchNo")?.GetValue(d, null) : null,
                        logId = d != null ? d.GetType().GetProperty("logId")?.GetValue(d, null) : null,
                        personTotal = ids.Count,
                        running = one.Ok,
                        message = one.Message
                    });
                }
                return AttResult.Success(new
                {
                    results,
                    total = groups.Count,
                    successDevices = results.Count(r => (bool)r.GetType().GetProperty("ok").GetValue(r, null)),
                    message = "名单下传重试已受理，新日志由服务侧写入"
                });
            }
        }
    }
}
