using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Http;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 生物识别消费机管理（文档第十三章，CS 的 TfrmFPManagerXF / SF_0107）。
    /// CS 窗体五个页签中三个在运行期被隐藏（下载考勤数据、考勤机管理、定时任务），
    /// BS 只实现可见的两个：生物识别信息设置、名单下传日志，隐藏页签不建接口、不占权限码。
    /// 十个动作全部保留，差异只在载体：CS 逐台串行、结果弹消息框；BS 固化为批次（BS_BioSyncLog）并可追溯。
    /// </summary>
    [RoutePrefix("api/consume/biometric")]
    public class BsConsumeBiometricController : BsConsumeControllerBase
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        private static string ClientIp
        {
            get
            {
                var context = System.Web.HttpContext.Current;
                return context == null || context.Request == null ? null : context.Request.UserHostAddress;
            }
        }

        /// <summary>
        /// 设备清单：KQ_UseType 2–11 为本模块管辖范围（1 为 IC/ID，由采集服务负责）。
        /// 通讯状态读 ST_MOC.Comm_Status，与端机状态页同源；BS_MocExt.Online_Status 只作派生展示。
        /// </summary>
        private const string DeviceSql = @"
SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName, m.Area_No AS areaNo, a.Area_Name AS areaName,
       ISNULL(m.KQ_UseType, 0) AS kqUseType, m.moc_sn AS mocSn, m.moc_model AS mocModel,
       m.IP_Addr AS ipAddr, m.Addr485 AS addr485, m.MOC_Type AS mocType, m.Telphone AS telphone,
       ISNULL(m.Comm_Status, 0) AS commStatus, ISNULL(m.Download_Status, 0) AS downloadStatus,
       m.Download_Time AS downloadTime, m.Comm_Content AS commContent,
       ISNULL(x.Is_Enabled, 1) AS enabled, ISNULL(x.Online_Status, 0) AS onlineStatus,
       x.Last_Heartbeat AS lastHeartbeat, x.Fw_Version AS fwVersion,
       x.Face_Capacity AS faceCapacity, x.Face_Count AS faceCount, ISNULL(x.Sync_Lock, 0) AS syncLock,
       (SELECT MAX(l.End_Time) FROM dbo.BS_BioSyncLog l WHERE l.MOC_No = m.MOC_No) AS lastSyncTime,
       (SELECT COUNT(1) FROM dbo.BS_BioSyncLog l WHERE l.MOC_No = m.MOC_No) AS batchCount,
       (SELECT COUNT(1) FROM dbo.BS_BioSyncLog l WHERE l.MOC_No = m.MOC_No AND l.End_Time IS NULL) AS runningBatches
  FROM dbo.ST_MOC m
  LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
  LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No
 WHERE m.System_No = 'SF' AND ISNULL(m.KQ_UseType, 0) BETWEEN 2 AND 11";

        /* ---------------- 设备 ---------------- */

        /// <summary>GET api/consume/biometric/terminals：设备列表（含通讯状态）。</summary>
        [HttpGet]
        [Route("terminals")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult Terminals(string areaNo = null, string keyword = null, bool? online = null)
        {
            var db = OpenDb();
            var where = string.Empty;
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                where += " AND m.Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (m.MOC_No LIKE @key OR m.MOC_Name LIKE @key OR m.moc_sn LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (online == true)
            {
                where += " AND ISNULL(m.Comm_Status, 0) = 1";
            }

            var items = db.Query<ConsumeBioDeviceRow>(DeviceSql + where + " ORDER BY LEN(m.MOC_No), m.MOC_No",
                parameters.ToArray());
            foreach (var item in items) FillDevice(item);

            return BsApi.Ok(new
            {
                total = items.Count,
                items,
                onlineCount = items.Count(item => item.commStatus == 1),
                useTypes = ConsumeMoc.UseTypes.Where(item => item.useType >= 2)
                    .Select(item => new { value = item.useType, label = item.label }),
                scopeHint = "勾选是全局的，切换页签不丢失；所有动作作用于勾选设备",
            });
        }

        /// <summary>GET api/consume/biometric/terminals/{mocNo}：设备详情与容量。</summary>
        [HttpGet]
        [Route("terminals/{mocNo}")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult Detail(string mocNo = null)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
            if (device == null) return BsApi.Fail((HttpStatusCode)404, "40404", "该设备不是生物识别机型，或已被删除");
            FillDevice(device);

            var logs = db.Query<ConsumeBioLogRow>(@"
SELECT TOP 10 Log_ID AS logId, MOC_No AS mocNo, Batch_No AS batchNo, Op_Type AS opType, Person_Total AS personTotal,
       Success_Count AS successCount, Fail_Count AS failCount, Start_Time AS startTime, End_Time AS endTime, Operator AS opUser
  FROM dbo.BS_BioSyncLog WHERE MOC_No = @no ORDER BY Log_ID DESC", SqlSession.P("@no", no));
            foreach (var log in logs)
            {
                log.opText = BioBatch.OpText(log.opType);
                log.running = log.endTime == null;
            }

            return BsApi.Ok(new
            {
                device,
                logs,
                opTypes = OpTypeOptions(),
                supportsPersonOps = ConsumeMoc.SupportsPersonOps(device.kqUseType),
                useServerChannel = ConsumeMoc.UseServerChannel(device.kqUseType),
                serviceAddress = DescribeAddress(db),
            });
        }

        /* ---------------- 人员 ---------------- */

        /// <summary>
        /// GET api/consume/biometric/persons：人员列表，按部门（含下级）/关键字过滤，
        /// 附带注册数与人脸、掌静脉特征标记。取数口径照搬 CS：
        /// 注册数按 FP_Type &lt;= 200 且 &lt;&gt; 11 且特征非空计数，人脸按 30/130/12、掌静脉按 131/132 判断存在性。
        /// </summary>
        [HttpGet]
        [Route("persons")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult Persons(string deptNo = null, string keyword = null, bool onlyRegistered = false, int page = 1, int pageSize = 50)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 50);

            var db = OpenDb();
            var where = " WHERE ISNULL(p.Is_Del, 0) = 0";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(deptNo))
            {
                where += " AND d.Dept_No LIKE @deptLike";
                parameters.Add(SqlSession.P("@deptLike", ConsumeRules.Trim(deptNo) + "%"));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key OR p.Card_No LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (onlyRegistered)
            {
                where += @" AND EXISTS (SELECT 1 FROM dbo.ST_Fingerprint f
                                          WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0
                                            AND f.FP_Type <= 200 AND f.FP_Type <> 11 AND DATALENGTH(f.FP_Data) > 0)";
            }

            var total = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.ST_Person p LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID" + where,
                parameters.ToArray());

            var items = db.Query<ConsumeBioPersonRow>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_ID AS deptId, d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       ISNULL((SELECT COUNT(1) FROM dbo.ST_Fingerprint f
                WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0
                  AND f.FP_Type <= 200 AND f.FP_Type <> 11 AND DATALENGTH(f.FP_Data) > 0), 0) AS regCount,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.ST_Fingerprint f
                          WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0
                            AND f.FP_Type IN (30, 130, 12) AND DATALENGTH(f.FP_Data) > 0) THEN 1 ELSE 0 END AS hasFace,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.ST_Fingerprint f
                          WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0
                            AND f.FP_Type IN (131, 132) AND DATALENGTH(f.FP_Data) > 0) THEN 1 ELSE 0 END AS hasVein,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.ST_PersonPhoto ph
                          WHERE ph.Person_ID = p.Person_ID AND DATALENGTH(ph.Photo) > 0) THEN 1 ELSE 0 END AS hasPhoto,
       ISNULL((SELECT TOP 1 f.User_type FROM dbo.ST_Fingerprint f
                WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0 ORDER BY f.ID_KEY), 0) AS userType
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID" + where + @"
 ORDER BY p.Person_No", parameters.ToArray());

            var list = items.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            foreach (var row in list) FillPerson(row);

            return BsApi.Ok(new
            {
                total,
                items = list,
                departments = LoadDepartments(db),
                userTypes = new[]
                {
                    new { value = 0, label = "用户" }, new { value = 1, label = "管理员" }, new { value = 2, label = "登记员" },
                },
                hint = "人员编号须为数值才能下发（硬件按数值寻址）；无特征的人员会在预演中被列出",
            });
        }

        /* ---------------- 下发与回收 ---------------- */

        /// <summary>POST api/consume/biometric/terminals/{mocNo}/preview：下发预演，返回人数与跳过名单。</summary>
        [HttpPost]
        [Route("terminals/{mocNo}/preview")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Preview(string mocNo, [FromBody] ConsumeBioScopeRequest request)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
            if (device == null) return BsApi.Fail((HttpStatusCode)404, "40404", "该设备不是生物识别机型，或已被删除");
            var blocked = CheckDevice(device, request != null && request.CheckUpload == true);
            if (blocked != null) return blocked;

            var scope = BuildScope(db, request);
            var capacity = device.faceCapacity.HasValue && device.faceCapacity.Value > 0 ? device.faceCapacity.Value : 5000;

            return BsApi.Ok(new
            {
                mocNo = no,
                mocName = device.mocName,
                device.faceCapacity,
                capacity,
                scope.total,
                scope.withFeature,
                scope.nonNumeric,
                scope.noDept,
                scope.skipped,
                scope.truncated,
                overCapacity = scope.withFeature > capacity,
                message = scope.withFeature > capacity
                    ? string.Format(CultureInfo.InvariantCulture, "将下发 {0} 人，超过设备容量 {1}，请分批或先清空设备", scope.withFeature, capacity)
                    : string.Format(CultureInfo.InvariantCulture, "将下发 {0} 人", scope.withFeature)
                      + (scope.skipped.Count > 0 ? string.Format(CultureInfo.InvariantCulture, "，其中 {0} 人将被跳过", scope.skipped.Count) : string.Empty),
            });
        }

        /// <summary>POST api/consume/biometric/terminals/{mocNo}/sync：单台执行上传员工信息。</summary>
        [HttpPost]
        [Route("terminals/{mocNo}/sync")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Sync(string mocNo, [FromBody] ConsumeBioScopeRequest request)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
            if (device == null) return BsApi.Fail((HttpStatusCode)404, "40404", "该设备不是生物识别机型，或已被删除");
            var blocked = CheckDevice(device, true);
            if (blocked != null) return blocked;

            var scope = BuildScope(db, request);
            if (scope.withFeature == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "范围内没有可下发人员（需有特征且人员编号为数值）");
            var capacity = device.faceCapacity.HasValue && device.faceCapacity.Value > 0 ? device.faceCapacity.Value : 5000;
            if (scope.withFeature > capacity)
                return BsApi.Fail((HttpStatusCode)409, "40406",
                    string.Format(CultureInfo.InvariantCulture, "将下发 {0} 人，超过设备容量 {1}，请分批下发或先清空设备", scope.withFeature, capacity));

            try
            {
                // 全部在册人员不带 IDS，让服务端一次全量下发（也能按 del_person 配置清理终端多余人员）；
                // 按部门/按人勾选才带 IDS 限定范围。
                var scoped = (request != null && request.PersonNos != null && request.PersonNos.Count > 0)
                    || (request != null && !string.IsNullOrWhiteSpace(request.DeptNo));
                var accepted = BioBatch.Accept(db, no, BioBatch.OpUpload, "PushList", request != null && request.Increment == true,
                    scope.withFeature, scope.skipped, CurrentUser, scoped ? string.Join(",", scope.personIds) : null);
                ConsumeLog.Write(db, "BS_BioSyncLog", accepted.batchNo, "SYNC", null, null,
                    string.Format(CultureInfo.InvariantCulture, "设备 {0} 上传人员：{1} 人（跳过 {2} 人）", no, scope.withFeature, scope.skipped.Count),
                    CurrentUser, ClientIp);
                BsAudit.Log("consume-biometric", "sync", "biosync", accepted.batchNo, null,
                    new { total = scope.withFeature, increment = request != null && request.Increment == true });

                return BsApi.Ok(new
                {
                    batchNo = accepted.batchNo,
                    mocNo = no,
                    personTotal = scope.withFeature,
                    running = accepted.running,
                    message = accepted.message,
                });
            }
            catch (BioBusyException ex)
            {
                return BsApi.Fail((HttpStatusCode)409, "40405", ex.Message);
            }
        }

        /// <summary>POST api/consume/biometric/terminals/batch-sync：批量上传（多台，一台一个批次）。</summary>
        [HttpPost]
        [Route("terminals/batch-sync")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult BatchSync([FromBody] ConsumeBioBatchRequest request)
        {
            var mocNos = Normalize(request == null ? null : request.MocNos);
            if (mocNos.Count == 0) return BsApi.BadRequest("请先勾选终端");

            var db = OpenDb();
            var results = new List<object>();
            var accepted = 0;
            var skipped = 0;

            foreach (var no in mocNos)
            {
                var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
                if (device == null)
                {
                    skipped++;
                    results.Add(new { mocNo = no, ok = false, message = "不是生物识别机型或已删除" });
                    continue;
                }
                var blocked = CheckDevice(device, true);
                if (blocked != null)
                {
                    skipped++;
                    results.Add(new { mocNo = no, ok = false, message = BlockedMessage(device) });
                    continue;
                }

                var scope = BuildScope(db, new ConsumeBioScopeRequest
                {
                    DeptNo = request == null ? null : request.DeptNo,
                    PersonNos = request == null ? null : request.PersonNos,
                });
                if (scope.withFeature == 0)
                {
                    skipped++;
                    results.Add(new { mocNo = no, ok = false, message = "范围内没有可下发人员" });
                    continue;
                }

                try
                {
                    var scoped = (request != null && request.PersonNos != null && request.PersonNos.Count > 0)
                        || (request != null && !string.IsNullOrWhiteSpace(request.DeptNo));
                    var one = BioBatch.Accept(db, no, BioBatch.OpUpload, "PushList", request != null && request.Increment == true,
                        scope.withFeature, scope.skipped, CurrentUser, scoped ? string.Join(",", scope.personIds) : null);
                    accepted++;
                    results.Add(new { mocNo = no, ok = true, batchNo = one.batchNo, personTotal = scope.withFeature, running = one.running });
                }
                catch (BioBusyException ex)
                {
                    skipped++;
                    results.Add(new { mocNo = no, ok = false, message = ex.Message });
                }
            }

            BsAudit.Log("consume-biometric", "batch-sync", "biosync", null, null,
                new { total = mocNos.Count, accepted, skipped });

            return BsApi.Ok(new
            {
                total = mocNos.Count,
                accepted,
                skipped,
                results,
                message = accepted == 0
                    ? "没有终端被受理，请检查设备状态与人员范围"
                    : string.Format(CultureInfo.InvariantCulture, "{0} 台终端已受理", accepted),
            });
        }

        /// <summary>POST api/consume/biometric/terminals/download：从终端下载员工信息（Op_Type 2）。</summary>
        [HttpPost]
        [Route("terminals/download")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Download([FromBody] ConsumeBioBatchRequest request)
        {
            var mocNos = Normalize(request == null ? null : request.MocNos);
            if (mocNos.Count == 0) return BsApi.BadRequest("请先勾选终端");

            var db = OpenDb();
            var results = new List<object>();
            foreach (var no in mocNos)
            {
                var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
                if (device == null || !device.enabled)
                {
                    results.Add(new { mocNo = no, ok = false, message = "设备不存在或已停用" });
                    continue;
                }

                try
                {
                    // 内置映射 DownloadPerson=(9,1)，与 CS btnGetEnrollData 的 fnExecServerCmd(9,1,ID) 一致；
                    // 传 Person_ID 表示只下载选中人员，不传则服务端按 ST_Person 全员下载。
                    var one = BioBatch.Accept(db, no, BioBatch.OpDownload, "DownloadPerson", false,
                        request == null || request.PersonNos == null ? 0 : request.PersonNos.Count,
                        new List<object>(), CurrentUser, PersonIdsOf(db, request == null ? null : request.PersonNos));
                    results.Add(new { mocNo = no, ok = true, batchNo = one.batchNo, running = one.running, message = one.message });
                }
                catch (BioBusyException ex)
                {
                    results.Add(new { mocNo = no, ok = false, message = ex.Message });
                }
            }

            BsAudit.Log("consume-biometric", "download", "biosync", null, null, new { mocNos });
            return BsApi.Ok(new { total = mocNos.Count, results });
        }

        /// <summary>POST api/consume/biometric/terminals/delete-person：删除终端上的人员特征（Op_Type 3）。</summary>
        [HttpPost]
        [Route("terminals/delete-person")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult DeletePerson([FromBody] ConsumeBioBatchRequest request)
        {
            var mocNos = Normalize(request == null ? null : request.MocNos);
            var personNos = Normalize(request == null ? null : request.PersonNos);
            if (mocNos.Count == 0 || personNos.Count == 0) return BsApi.BadRequest("请勾选终端与人员");

            if (!string.Equals(ConsumeRules.Trim(request == null ? null : request.ConfirmText), "删除", StringComparison.Ordinal))
                return BsApi.BadRequest("删除终端人员属于危险操作，请输入“删除”确认");

            var db = OpenDb();
            var results = new List<object>();
            foreach (var no in mocNos)
            {
                var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
                if (device == null)
                {
                    results.Add(new { mocNo = no, ok = false, message = "设备不存在" });
                    continue;
                }
                // V1303：机型 4 不支持按人操作，提交前拦截
                if (!ConsumeMoc.SupportsPersonOps(device.kqUseType))
                {
                    results.Add(new { mocNo = no, ok = false, message = "人脸 F5501/F5502 机型不支持删除终端人员，请在设备上直接操作" });
                    continue;
                }

                try
                {
                    // 服务端 sIDs 为空时会拼出 `Person_ID in ()`；部分机型还会按“全删”处理，
                    // 因此人员映射不到 ID 时必须直接拦下，绝不能把空 IDS 发下去。
                    var ids = PersonIdsOf(db, personNos);
                    if (string.IsNullOrEmpty(ids))
                    {
                        results.Add(new { mocNo = no, ok = false, message = "选中人员不存在或已删除，未下发删除指令" });
                        continue;
                    }
                    var one = BioBatch.Accept(db, no, BioBatch.OpDelete, "DeletePerson", false, personNos.Count,
                        personNos.Select(no2 => (object)new { personNo = no2 }).ToList(), CurrentUser, ids);
                    results.Add(new { mocNo = no, ok = true, batchNo = one.batchNo, running = one.running });
                }
                catch (BioBusyException ex)
                {
                    results.Add(new { mocNo = no, ok = false, message = ex.Message });
                }
            }

            BsAudit.Log("consume-biometric", "delete-person", "biosync", null, null, new { mocNos, personNos });
            return BsApi.Ok(new { total = mocNos.Count, personTotal = personNos.Count, results });
        }

        /// <summary>POST api/consume/biometric/terminals/clear：清空终端人员（Op_Type 4），需输入设备编号确认。</summary>
        [HttpPost]
        [Route("terminals/clear")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Clear([FromBody] ConsumeBioClearRequest request)
        {
            var mocNos = Normalize(request == null ? null : request.MocNos);
            if (mocNos.Count == 0) return BsApi.BadRequest("请先勾选终端");

            var db = OpenDb();
            var results = new List<object>();
            foreach (var no in mocNos)
            {
                string confirm = null;
                if (request != null && request.ConfirmTextMap != null && request.ConfirmTextMap.ContainsKey(no))
                    confirm = request.ConfirmTextMap[no];
                else if (mocNos.Count == 1 && request != null)
                    confirm = request.ConfirmText;

                if (!string.Equals(ConsumeRules.Trim(confirm), no, StringComparison.Ordinal))
                {
                    results.Add(new { mocNo = no, ok = false, message = string.Format(CultureInfo.InvariantCulture, "请输入设备编号 {0} 确认", no) });
                    continue;
                }

                var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
                if (device == null)
                {
                    results.Add(new { mocNo = no, ok = false, message = "设备不存在" });
                    continue;
                }

                try
                {
                    var one = BioBatch.Accept(db, no, BioBatch.OpClear, "ClearPerson", false, 0,
                        new List<object>(), CurrentUser);
                    db.Exec("UPDATE dbo.BS_MocExt SET Face_Count = 0 WHERE MOC_No = @no", SqlSession.P("@no", no));
                    results.Add(new { mocNo = no, ok = true, batchNo = one.batchNo, running = one.running });
                }
                catch (BioBusyException ex)
                {
                    results.Add(new { mocNo = no, ok = false, message = ex.Message });
                }
            }

            BsAudit.Log("consume-biometric", "clear", "biosync", null, null, new { mocNos });
            return BsApi.Ok(new { total = mocNos.Count, results });
        }

        /* ---------------- 特征维护 ---------------- */

        /// <summary>POST api/consume/biometric/persons/unenroll：注销人员生物特征（库内 IS_Del=1，并同步删除终端）。</summary>
        [HttpPost]
        [Route("persons/unenroll")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Unenroll([FromBody] ConsumeBioBatchRequest request)
        {
            var personNos = Normalize(request == null ? null : request.PersonNos);
            if (personNos.Count == 0) return BsApi.BadRequest("请选择需要注销特征的人员");
            if (!string.Equals(ConsumeRules.Trim(request == null ? null : request.ConfirmText), "注销", StringComparison.Ordinal))
                return BsApi.BadRequest("注销特征属于危险操作，请输入“注销”确认");

            var db = OpenDb();
            var affected = db.Exec(@"
UPDATE f SET f.IS_Del = 1, f.Update_Time = GETDATE()
  FROM dbo.ST_Fingerprint f
  JOIN dbo.ST_Person p ON p.Person_ID = f.Person_Id
 WHERE p.Person_No IN (" + InList(personNos) + ") AND ISNULL(f.IS_Del, 0) = 0 AND f.FP_Type <> 11");

            var mocNos = Normalize(request == null ? null : request.MocNos);
            var results = new List<object>();
            foreach (var no in mocNos)
            {
                try
                {
                    var one = BioBatch.Accept(db, no, BioBatch.OpUnenroll, "DeletePerson", false, personNos.Count,
                        personNos.Select(no2 => (object)new { personNo = no2 }).ToList(), CurrentUser,
                        PersonIdsOf(db, personNos));
                    results.Add(new { mocNo = no, ok = true, batchNo = one.batchNo, running = one.running });
                }
                catch (BioBusyException ex)
                {
                    results.Add(new { mocNo = no, ok = false, message = ex.Message });
                }
            }

            ConsumeLog.WriteSummary(db, "ST_Fingerprint", string.Join(",", personNos.Take(5)), "UPDATE",
                string.Format(CultureInfo.InvariantCulture, "注销特征 {0} 条，涉及 {1} 人", affected, personNos.Count), CurrentUser, ClientIp);
            BsAudit.Log("consume-biometric", "unenroll", "st_fingerprint", null, null, new { personNos, affected });

            return BsApi.Ok(new
            {
                affected,
                personTotal = personNos.Count,
                terminalTasks = results,
                message = string.Format(CultureInfo.InvariantCulture, "已注销 {0} 条特征记录", affected)
                          + (mocNos.Count > 0
                              ? string.Format(CultureInfo.InvariantCulture, "，并向 {0} 台终端发出删除指令", mocNos.Count)
                              : string.Empty),
            });
        }

        /// <summary>POST api/consume/biometric/persons/user-type：批量修改员工终端机权限（0 用户/1 管理员/2 登记员）。</summary>
        [HttpPost]
        [Route("persons/user-type")]
        [BsRequire("consume:biometric:update")]
        public IHttpActionResult UserType([FromBody] ConsumeBioUserTypeRequest request)
        {
            var personNos = Normalize(request == null ? null : request.PersonNos);
            if (personNos.Count == 0) return BsApi.BadRequest("请选择需要修改权限的人员");
            var userType = request == null || !request.UserType.HasValue ? 0 : request.UserType.Value;
            if (userType < 0 || userType > 2) return BsApi.BadRequest("终端机权限只有 0 用户、1 管理员、2 登记员 三档");

            var db = OpenDb();
            var affected = db.Exec(@"
UPDATE f SET f.User_type = @t, f.Update_Time = GETDATE()
  FROM dbo.ST_Fingerprint f
  JOIN dbo.ST_Person p ON p.Person_ID = f.Person_Id
 WHERE p.Person_No IN (" + InList(personNos) + ") AND ISNULL(f.IS_Del, 0) = 0", SqlSession.P("@t", (byte)userType));

            ConsumeLog.WriteSummary(db, "ST_Fingerprint", string.Join(",", personNos.Take(5)), "UPDATE",
                string.Format(CultureInfo.InvariantCulture, "终端机权限改为 {0}，影响 {1} 条特征记录", userType, affected), CurrentUser, ClientIp);
            BsAudit.Log("consume-biometric", "user-type", "st_fingerprint", null, null,
                new { personNos, userType, affected });

            return BsApi.Ok(new
            {
                affected,
                personTotal = personNos.Count,
                message = affected == 0
                    ? "所选人员尚未注册任何生物特征，权限未落库；请先采集或上传特征"
                    : string.Format(CultureInfo.InvariantCulture, "已修改 {0} 条特征记录的终端机权限", affected),
            });
        }

        /* ---------------- 导入导出 ---------------- */

        /* ---------------- 名单下传日志 ---------------- */

        /// <summary>GET api/consume/biometric/name-logs：名单下传日志（直接读 st_moc_upload_name_log，与 CS 共享）。</summary>
        [HttpGet]
        [Route("name-logs")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult NameLogs(string mocNo = null, string from = null, int? state = null, string keyword = null, int page = 1, int pageSize = 50)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 50);

            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(mocNo))
            {
                where += " AND l.moc_no = @moc";
                parameters.Add(SqlSession.P("@moc", ConsumeRules.Trim(mocNo)));
            }
            if (!string.IsNullOrWhiteSpace(from))
            {
                where += " AND l.upload_time >= @from";
                parameters.Add(SqlSession.P("@from", ParseDate(from) ?? DateTime.Today.AddDays(-7)));
            }
            if (state.HasValue)
            {
                where += " AND l.state = @state";
                parameters.Add(SqlSession.P("@state", state.Value));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }

            var total = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.st_moc_upload_name_log l
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = l.person_id" + where, parameters.ToArray());

            var items = db.Query<ConsumeBioNameLogRow>(@"
SELECT l.ID_KEY AS logId, l.moc_no AS mocNo, m.MOC_Name AS mocName,
       l.person_id AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_No AS deptNo, d.Dept_Name AS deptName, l.upload_time AS uploadTime,
       l.state AS state, l.err_msg AS errorMsg
  FROM dbo.st_moc_upload_name_log l
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = l.person_id
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_MOC m ON m.MOC_No = l.moc_no" + where + @"
 ORDER BY l.ID_KEY DESC", parameters.ToArray());

            var list = items.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            foreach (var row in list) row.stateText = NameLogStateText(row.state);

            return BsApi.Ok(new
            {
                total,
                items = list,
                states = new[]
                {
                    new { value = 1, label = "下传成功" }, new { value = -1, label = "下传失败" },
                    new { value = 0, label = "未执行" },
                },
                hint = "日志由消费服务写入，BS 只读与触发重试，不修改历史行",
            });
        }

        /// <summary>POST api/consume/biometric/name-logs/retry：下传选中名单（重发指令，日志由服务侧新增）。</summary>
        [HttpPost]
        [Route("name-logs/retry")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult NameRetry([FromBody] ConsumeBioNameRetryRequest request)
        {
            var logIds = request == null || request.LogIds == null ? new List<long>() : request.LogIds;
            if (logIds.Count == 0) return BsApi.BadRequest("请选择需要重试的日志");

            var db = OpenDb();
            var rows = db.Query<ConsumeBioNameLogRow>(@"
SELECT l.ID_KEY AS logId, l.moc_no AS mocNo, p.Person_No AS personNo
  FROM dbo.st_moc_upload_name_log l
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = l.person_id
 WHERE l.ID_KEY IN (" + string.Join(",", logIds.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")");

            var grouped = rows
                .Where(row => !string.IsNullOrWhiteSpace(row.mocNo))
                .GroupBy(row => ConsumeRules.Trim(row.mocNo))
                .ToList();

            var results = new List<object>();
            foreach (var group in grouped)
            {
                var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no",
                    SqlSession.P("@no", group.Key));
                if (device == null)
                {
                    results.Add(new { mocNo = group.Key, ok = false, message = "设备不存在或已不是生物识别机型" });
                    continue;
                }
                if (!ConsumeMoc.SupportsPersonOps(device.kqUseType))
                {
                    results.Add(new { mocNo = group.Key, ok = false, message = "该机型不支持按人下传，请在设备上操作" });
                    continue;
                }

                var personNos = group.Select(row => ConsumeRules.Trim(row.personNo))
                    .Where(no => no.Length > 0).Distinct().ToList();
                try
                {
                    var one = BioBatch.Accept(db, group.Key, BioBatch.OpUpload, "PushList", true, personNos.Count,
                        new List<object>(), CurrentUser, PersonIdsOf(db, personNos));
                    results.Add(new { mocNo = group.Key, ok = true, batchNo = one.batchNo, personTotal = personNos.Count, running = one.running });
                }
                catch (BioBusyException ex)
                {
                    results.Add(new { mocNo = group.Key, ok = false, message = ex.Message });
                }
            }

            BsAudit.Log("consume-biometric", "name-retry", "biosync", null, null,
                new { logIds, terminals = grouped.Count });

            return BsApi.Ok(new
            {
                total = grouped.Count,
                results,
                message = grouped.Count == 0
                    ? "所选日志没有可重试的终端"
                    : string.Format(CultureInfo.InvariantCulture, "已向 {0} 台终端重发名单", grouped.Count),
            });
        }

        /* ---------------- 批次记录 ---------------- */

        /// <summary>GET api/consume/biometric/logs：批次记录列表（替代 CS 的“名单下传日志”页签中的批次视图）。</summary>
        [HttpGet]
        [Route("logs")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult Logs(string mocNo = null, int? opType = null, string from = null, string to = null, int page = 1, int pageSize = 50)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 50);

            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(mocNo))
            {
                where += " AND l.MOC_No = @moc";
                parameters.Add(SqlSession.P("@moc", ConsumeRules.Trim(mocNo)));
            }
            if (opType.HasValue && opType.Value > 0)
            {
                where += " AND l.Op_Type = @op";
                parameters.Add(SqlSession.P("@op", opType.Value));
            }
            if (!string.IsNullOrWhiteSpace(from))
            {
                where += " AND l.Start_Time >= @from";
                parameters.Add(SqlSession.P("@from", ParseDate(from) ?? DateTime.Today.AddDays(-30)));
            }
            if (!string.IsNullOrWhiteSpace(to))
            {
                where += " AND l.Start_Time < @to";
                parameters.Add(SqlSession.P("@to", (ParseDate(to) ?? DateTime.Today).AddDays(1)));
            }

            var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_BioSyncLog l" + where, parameters.ToArray());
            var items = db.Query<ConsumeBioLogRow>(@"
SELECT l.Log_ID AS logId, l.MOC_No AS mocNo, m.MOC_Name AS mocName, l.Batch_No AS batchNo, l.Op_Type AS opType,
       l.Person_Total AS personTotal, l.Success_Count AS successCount, l.Fail_Count AS failCount,
       l.Start_Time AS startTime, l.End_Time AS endTime, l.Operator AS opUser
  FROM dbo.BS_BioSyncLog l
  LEFT JOIN dbo.ST_MOC m ON m.MOC_No = l.MOC_No" + where + @"
 ORDER BY l.Log_ID DESC", parameters.ToArray());

            foreach (var item in items)
            {
                item.opText = BioBatch.OpText(item.opType);
                item.running = item.endTime == null;
            }

            return BsApi.Ok(new
            {
                total,
                items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                opTypes = OpTypeOptions(),
            });
        }

        /// <summary>GET api/consume/biometric/logs/{logId}：批次明细。</summary>
        [HttpGet]
        [Route("logs/{logId:long}")]
        [BsRequire("consume:biometric:view")]
        public IHttpActionResult LogDetail(long logId)
        {
            var db = OpenDb();
            var row = db.QuerySingle<ConsumeBioLogRow>(@"
SELECT Log_ID AS logId, MOC_No AS mocNo, Batch_No AS batchNo, Op_Type AS opType, Person_Total AS personTotal,
       Success_Count AS successCount, Fail_Count AS failCount, Start_Time AS startTime, End_Time AS endTime,
       Detail AS detail, Operator AS opUser
  FROM dbo.BS_BioSyncLog WHERE Log_ID = @id", SqlSession.P("@id", logId));
            if (row == null) return BsApi.Fail((HttpStatusCode)404, "40404", "批次记录不存在");

            row.opText = BioBatch.OpText(row.opType);
            row.running = row.endTime == null;
            return BsApi.Ok(new
            {
                row,
                running = row.running,
                retryable = row.failCount > 0 && !row.running,
            });
        }

        /// <summary>POST api/consume/biometric/logs/{logId}/retry：失败人员重试（新批次，不复用旧批次）。</summary>
        [HttpPost]
        [Route("logs/{logId:long}/retry")]
        [BsRequire("consume:biometric:sync")]
        public IHttpActionResult Retry(long logId)
        {
            var db = OpenDb();
            var source = db.QuerySingle<ConsumeBioLogRow>(@"
SELECT Log_ID AS logId, MOC_No AS mocNo, Batch_No AS batchNo, Op_Type AS opType,
       Person_Total AS personTotal, Success_Count AS successCount, Fail_Count AS failCount, Detail AS detail,
       Start_Time AS startTime, End_Time AS endTime
  FROM dbo.BS_BioSyncLog WHERE Log_ID = @id", SqlSession.P("@id", logId));
            if (source == null) return BsApi.Fail((HttpStatusCode)404, "40404", "批次记录不存在");
            if (source.endTime == null) return BsApi.Fail((HttpStatusCode)409, "40406", "该批次仍在进行中，请等待结束");
            if (source.failCount <= 0) return BsApi.Fail((HttpStatusCode)409, "40406", "该批次没有失败人员，无需重试");

            var device = db.QuerySingle<ConsumeBioDeviceRow>(DeviceSql + " AND m.MOC_No = @no",
                SqlSession.P("@no", source.mocNo));
            if (device == null) return BsApi.Fail((HttpStatusCode)404, "40404", "设备不存在或已不是生物识别机型");

            string action;
            if (source.opType == BioBatch.OpDelete || source.opType == BioBatch.OpUnenroll) action = "DeletePerson";
            else if (source.opType == BioBatch.OpClear) action = "ClearPerson";
            else action = "PushList";

            try
            {
                var one = BioBatch.Accept(db, ConsumeRules.Trim(source.mocNo), source.opType, action, true,
                    source.failCount, new List<object>(), CurrentUser);
                BsAudit.Log("consume-biometric", "retry", "biosync", one.batchNo, null,
                    new { source = source.batchNo, total = source.failCount });

                return BsApi.Ok(new
                {
                    batchNo = one.batchNo,
                    mocNo = source.mocNo,
                    personTotal = source.failCount,
                    running = one.running,
                    message = one.message,
                });
            }
            catch (BioBusyException ex)
            {
                return BsApi.Fail((HttpStatusCode)409, "40405", ex.Message);
            }
        }

        /* ---------------- 内部实现 ---------------- */

        /// <summary>设备前置校验（V1301 机型、V1302 序列号与接入参数、停用）。checkPersonOps 对应 V1303。</summary>
        private static IHttpActionResult CheckDevice(ConsumeBioDeviceRow device, bool checkPersonOps)
        {
            if (!device.enabled) return BsApi.Fail((HttpStatusCode)409, "40406", "设备已停用，请先在终端机设置中启用");
            if (checkPersonOps && !ConsumeMoc.SupportsPersonOps(device.kqUseType))
                return BsApi.Fail((HttpStatusCode)409, "40406", "人脸 F5501/F5502 机型不支持上传员工信息，请选择其它设备");
            if (string.IsNullOrWhiteSpace(device.mocSn))
                return BsApi.Fail((HttpStatusCode)409, "40406", "设备未配置序列号，不允许下发");
            if (string.IsNullOrWhiteSpace(device.ipAddr) && string.IsNullOrWhiteSpace(device.addr485))
                return BsApi.Fail((HttpStatusCode)409, "40406", "设备未配置接入参数（IP 或 485 机号），不允许下发");
            return null;
        }

        private static string BlockedMessage(ConsumeBioDeviceRow device)
        {
            if (!device.enabled) return "设备已停用";
            if (!ConsumeMoc.SupportsPersonOps(device.kqUseType)) return "该机型不支持上传员工信息";
            if (string.IsNullOrWhiteSpace(device.mocSn)) return "设备未配置序列号";
            if (string.IsNullOrWhiteSpace(device.ipAddr) && string.IsNullOrWhiteSpace(device.addr485)) return "设备未配置接入参数";
            return "设备不可下发";
        }

        /// <summary>
        /// 下发范围：按部门（含下级）、指定人员或全部启用人员。
        /// 判定口径照搬 CS：人员编号必须是数值（硬件按数值寻址），且须有有效特征（指纹/人脸/掌静脉）。
        /// </summary>
        private static ConsumeBioScope BuildScope(SqlSession db, ConsumeBioScopeRequest request)
        {
            var scope = new ConsumeBioScope();
            var where = " WHERE ISNULL(p.Is_Del, 0) = 0";
            var parameters = new List<SqlParameter>();

            var deptNo = ConsumeRules.Trim(request == null ? null : request.DeptNo);
            if (deptNo.Length > 0)
            {
                where += " AND d.Dept_No LIKE @deptLike";
                parameters.Add(SqlSession.P("@deptLike", deptNo + "%"));
            }
            var personNos = Normalize(request == null ? null : request.PersonNos);
            if (personNos.Count > 0)
            {
                where += " AND p.Person_No IN (" + InList(personNos) + ")";
            }

            var rows = db.Query<ConsumeBioPersonRow>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       ISNULL((SELECT COUNT(1) FROM dbo.ST_Fingerprint f
                WHERE f.Person_Id = p.Person_ID AND ISNULL(f.IS_Del, 0) = 0
                  AND f.FP_Type <= 200 AND f.FP_Type <> 11 AND DATALENGTH(f.FP_Data) > 0), 0) AS regCount,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.ST_PersonPhoto ph
                          WHERE ph.Person_ID = p.Person_ID AND DATALENGTH(ph.Photo) > 0) THEN 1 ELSE 0 END AS hasPhoto
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID" + where + " ORDER BY p.Person_No", parameters.ToArray());

            scope.total = rows.Count;
            foreach (var row in rows)
            {
                var personNo = ConsumeRules.Trim(row.personNo);
                if (row.regCount <= 0 && row.hasPhoto == 0)
                {
                    scope.skipped.Add(new { personNo, personName = row.personName, reason = "无有效人脸或指纹特征" });
                    continue;
                }
                if (personNo.Length == 0 || !personNo.All(char.IsDigit))
                {
                    scope.nonNumeric++;
                    scope.skipped.Add(new { personNo, personName = row.personName, reason = "人员编号非数值" });
                    continue;
                }
                if (string.IsNullOrWhiteSpace(row.deptNo)) scope.noDept++;
                scope.withFeature++;
                scope.personIds.Add(row.personId);
            }

            // 单批最多记录 2000 条跳过明细，超出截断（文档 15.9）
            if (scope.skipped.Count > 2000)
            {
                scope.skipped = scope.skipped.Take(2000).ToList();
                scope.truncated = true;
            }
            return scope;
        }

        private static List<object> LoadDepartments(SqlSession db)
        {
            var rows = db.Query<ConsumeBioDeptRow>(@"
SELECT d.Dept_ID AS deptId, d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       (SELECT COUNT(1) FROM dbo.ST_Person p WHERE p.Dept_ID = d.Dept_ID AND ISNULL(p.Is_Del, 0) = 0) AS personCount
  FROM dbo.ST_Department d
 WHERE ISNULL(d.Is_Del, 0) = 0
 ORDER BY d.Dept_No");

            var byNo = new Dictionary<string, ConsumeBioDeptRow>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.deptNo)) continue;
                var key = ConsumeRules.Trim(row.deptNo);
                if (!byNo.ContainsKey(key)) byNo.Add(key, row);
            }

            var result = new List<object>();
            foreach (var row in rows)
            {
                var parentNo = BsOrg.GetParentNo(row.deptNo);
                int? parentId = null;
                if (!string.IsNullOrEmpty(parentNo))
                {
                    ConsumeBioDeptRow parent;
                    if (byNo.TryGetValue(parentNo, out parent)) parentId = parent.deptId;
                }

                result.Add(new
                {
                    row.deptId,
                    deptNo = ConsumeRules.Trim(row.deptNo),
                    row.deptName,
                    parentId,
                    parentNo,
                    row.personCount,
                });
            }
            return result;
        }

        private static void FillDevice(ConsumeBioDeviceRow item)
        {
            item.useTypeLabel = ConsumeMoc.Label(item.kqUseType);
            item.capacityText = item.faceCapacity.HasValue && item.faceCapacity.Value > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}/{1}", item.faceCount ?? 0, item.faceCapacity.Value)
                : "-";
            item.commStatusText = item.commStatus == 1 ? "联机" : "脱机";
            item.onlineText = item.commStatusText;
            item.busyText = item.runningBatches > 0 ? "批次进行中" : (MocJob.IsBusy(item.commContent) ? "CS 端操作中" : null);
            item.readyToSync = item.enabled && !string.IsNullOrWhiteSpace(item.mocSn)
                               && (!string.IsNullOrWhiteSpace(item.ipAddr) || !string.IsNullOrWhiteSpace(item.addr485));
            item.supportsPersonOps = ConsumeMoc.SupportsPersonOps(item.kqUseType);
            item.useServerChannel = ConsumeMoc.UseServerChannel(item.kqUseType);
        }

        private static void FillPerson(ConsumeBioPersonRow row)
        {
            if (row.userType == 1) row.userTypeText = "管理员";
            else if (row.userType == 2) row.userTypeText = "登记员";
            else row.userTypeText = "用户";

            var personNo = ConsumeRules.Trim(row.personNo);
            row.canSync = personNo.Length > 0 && personNo.All(char.IsDigit);
            row.featureText = row.hasFace == 1 ? "人脸" : (row.hasVein == 1 ? "掌静脉" : (row.regCount > 0 ? "指纹" : "未注册"));
        }

        private static object[] OpTypeOptions()
        {
            return new object[]
            {
                new { value = BioBatch.OpUpload, label = "上传人员" },
                new { value = BioBatch.OpDownload, label = "下载人员" },
                new { value = BioBatch.OpDelete, label = "删除终端人员" },
                new { value = BioBatch.OpClear, label = "清空终端" },
                new { value = BioBatch.OpUnenroll, label = "注销特征" },
                new { value = BioBatch.OpEnroll, label = "采集特征" },
            };
        }

        private static string NameLogStateText(int state)
        {
            switch (state)
            {
                case 1: return "下传成功";
                case -1: return "下传失败";
                case 0: return "未执行";
                default: return "未知";
            }
        }

        private static string DescribeAddress(SqlSession db)
        {
            string error;
            var address = MocService.Resolve(db, out error);
            return address == null
                ? error ?? "无法确定消费服务地址"
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1}（{2}）", address.host, address.port, address.source);
        }

        private static List<string> Normalize(IEnumerable<string> values)
        {
            return (values ?? Enumerable.Empty<string>())
                .Select(ConsumeRules.Trim).Where(value => value.Length > 0)
                .Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// 人员编号 → ST_Person.Person_ID 列表（逗号分隔）。服务端 sIDs 要的是 Person_ID，
        /// 不是 Person_No；早先不下发 IDS，导致「上传选中人员」变成全量、删除人员直接报错。
        /// </summary>
        private static string PersonIdsOf(SqlSession db, IEnumerable<string> personNos)
        {
            var list = Normalize(personNos);
            if (list.Count == 0) return null;
            var rows = db.Query<ConsumeBioPersonRow>(
                "SELECT Person_ID AS personId, Person_No AS personNo FROM dbo.ST_Person WHERE Person_No IN (" +
                InList(list) + ")");
            return rows.Count == 0 ? null : string.Join(",", rows.Select(row => row.personId));
        }

        private static string InList(IEnumerable<string> values)
        {
            return string.Join(",", values.Select(value => "'" + value.Replace("'", "''") + "'"));
        }

        private static DateTime? ParseDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            DateTime result;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out result) ? result : (DateTime?)null;
        }

        private static string Cut(string value, int length)
        {
            var text = ConsumeRules.Trim(value);
            return text.Length <= length ? text : text.Substring(0, length);
        }

        /// <summary>构造附件下载响应：中文文件名走 RFC 5987，避免头部校验抛异常。</summary>
        private static HttpResponseMessage FileContent(byte[] bytes, string contentType, string fileName)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            if (string.IsNullOrWhiteSpace(fileName)) return response;

            var ascii = new string(fileName.Select(c => c <= 127 ? c : '_').ToArray());
            var header = "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(fileName);
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", header);
            return response;
        }
    }

    public class ConsumeBioDeviceRow
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string areaNo { get; set; }
        public string areaName { get; set; }
        public int kqUseType { get; set; }
        public string useTypeLabel { get; set; }
        public string mocSn { get; set; }
        public string mocModel { get; set; }
        public string ipAddr { get; set; }
        public string addr485 { get; set; }
        public string mocType { get; set; }
        public string telphone { get; set; }
        public int commStatus { get; set; }
        public string commStatusText { get; set; }
        public string commContent { get; set; }
        public string busyText { get; set; }
        public int downloadStatus { get; set; }
        public DateTime? downloadTime { get; set; }
        public bool enabled { get; set; }
        public int onlineStatus { get; set; }
        public DateTime? lastHeartbeat { get; set; }
        public string fwVersion { get; set; }
        public int? faceCapacity { get; set; }
        public int? faceCount { get; set; }
        public int syncLock { get; set; }
        public DateTime? lastSyncTime { get; set; }
        public int batchCount { get; set; }
        public int runningBatches { get; set; }
        public string capacityText { get; set; }
        public string onlineText { get; set; }
        public bool readyToSync { get; set; }
        public bool supportsPersonOps { get; set; }
        public bool useServerChannel { get; set; }
    }

    public class ConsumeBioLogRow
    {
        public long logId { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string batchNo { get; set; }
        public int opType { get; set; }
        public string opText { get; set; }
        public int personTotal { get; set; }
        public int successCount { get; set; }
        public int failCount { get; set; }
        public DateTime? startTime { get; set; }
        public DateTime? endTime { get; set; }
        public bool running { get; set; }
        public string detail { get; set; }
        public string opUser { get; set; }
    }

    public class ConsumeBioPersonRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public int regCount { get; set; }
        public int hasFace { get; set; }
        public int hasVein { get; set; }
        public int hasPhoto { get; set; }
        public int userType { get; set; }
        public string userTypeText { get; set; }
        public string featureText { get; set; }
        public bool canSync { get; set; }
    }

    public class ConsumeBioDeptRow
    {
        public int deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public int personCount { get; set; }
    }

    public class ConsumeBioFeatureRow
    {
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptNo { get; set; }
        public int fpType { get; set; }
        public long fpIndex { get; set; }
        public int userType { get; set; }
        public byte[] data { get; set; }
    }

    public class ConsumeBioNameLogRow
    {
        public long logId { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public int? personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public DateTime? uploadTime { get; set; }
        public int state { get; set; }
        public string stateText { get; set; }
        public string errorMsg { get; set; }
    }

    public class ConsumeBioScope
    {
        public int total { get; set; }
        public int withFeature { get; set; }
        public int nonNumeric { get; set; }
        public int noDept { get; set; }
        public bool truncated { get; set; }
        /// <summary>可下发人员的 ST_Person.Person_ID，按人下发时作为服务端 IDS 报文</summary>
        public List<int> personIds { get; set; }
        public List<object> skipped { get; set; }

        public ConsumeBioScope()
        {
            personIds = new List<int>();
            skipped = new List<object>();
        }
    }

    public class ConsumeBioScopeRequest
    {
        public string DeptNo { get; set; }
        public List<string> PersonNos { get; set; }
        public bool? Increment { get; set; }
        public bool? CheckUpload { get; set; }
    }

    public class ConsumeBioBatchRequest
    {
        public List<string> MocNos { get; set; }
        public List<string> PersonNos { get; set; }
        public string DeptNo { get; set; }
        public bool? Increment { get; set; }
        public string ConfirmText { get; set; }
    }

    public class ConsumeBioClearRequest
    {
        public List<string> MocNos { get; set; }
        public string ConfirmText { get; set; }
        public Dictionary<string, string> ConfirmTextMap { get; set; }
    }

    public class ConsumeBioUserTypeRequest
    {
        public List<string> PersonNos { get; set; }
        public int? UserType { get; set; }
    }

    public class ConsumeBioNameRetryRequest
    {
        public List<long> LogIds { get; set; }
    }
}
