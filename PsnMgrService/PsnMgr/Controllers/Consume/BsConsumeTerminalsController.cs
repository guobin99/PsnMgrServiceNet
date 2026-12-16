using PsnMgr.Bs;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Web.Http;
using System;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 终端机设置：ST_MOC（子系统 SF）。启停、在线状态与固件等扩展信息落在 BS_MocExt（一对一同主键），
    /// CS 端的 Download_Status/Download_Time 只在 BS 自己发起下发时回写，避免与 CS 的下发互相覆盖。
    /// </summary>
    [RoutePrefix("api/consume")]
    public class BsConsumeTerminalsController : BsConsumeControllerBase
    {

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
        /// 机型下拉：取值映射 CS 的 KQ_UseType（uMocSet.pas 第 125 行确证，文档 11.4）。
        /// 字典统一由 ConsumeMoc 提供，避免各控制器各写一份后再次走偏。
        /// </summary>
        private static readonly (int useType, string label)[] UseTypes =
            ConsumeMoc.UseTypes.Select(item => (item.useType, item.label)).ToArray();

        private const string SelectSql = @"
    SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName, m.System_No AS systemNo, m.Area_No AS areaNo, a.Area_Name AS areaName,
           m.MOC_Type AS mocType, m.IP_Addr AS ipAddr, m.Addr485 AS addr485, m.COM_No AS comNo,
           ISNULL(m.Consume_Mode, 1) AS consumeMode, ISNULL(m.Key_Type, 0) AS keyType, ISNULL(m.Discount_Kind, 0) AS discountKind,
           ISNULL(m.Limit_Fund, 99999) AS limitFund, ISNULL(m.Limit_Deal, 0) AS limitDeal,
           ISNULL(m.Unit_Number, 0) AS unitNumber, ISNULL(m.Unit, 0) AS unit, ISNULL(m.Unit_Price, 0) AS unitPrice,
           ISNULL(m.Is_FirstInput, 0) AS isFirstInput, ISNULL(m.Is_Discount, 1) AS isDiscount,
           ISNULL(m.Is_Correct, 1) AS isCorrect, ISNULL(m.Is_UseSubsidy, 1) AS isUseSubsidy,
           ISNULL(m.Is_OrderCtrl, 0) AS isOrderCtrl, ISNULL(m.KQ_MocType, 1) AS kqMocType,
           ISNULL(m.KQ_UseType, 0) AS kqUseType, m.Telphone AS telphone, m.Remark AS remark,
           ISNULL(m.Comm_Status, 0) AS commStatus, m.Comm_Content AS commContent,
           ISNULL(m.Download_Status, 0) AS downloadStatus, m.Download_Time AS downloadTime, m.name_down_time AS nameDownTime,
           ISNULL(m.Use_KQServer, 0) AS useKqServer, m.moc_model AS mocModel, m.moc_sn AS mocSn,
           ISNULL(x.Is_Enabled, 1) AS enabled, ISNULL(x.Online_Status, 0) AS onlineStatus, x.Last_Heartbeat AS lastHeartbeat,
           x.Fw_Version AS fwVersion, x.Face_Capacity AS faceCapacity, x.Face_Count AS faceCount,
           ISNULL(x.Sync_Policy, 0) AS syncPolicy, x.Sync_Interval AS syncInterval, x.BS_Remark AS bsRemark,
           (SELECT COUNT(1) FROM dbo.SF_MocConsumeMode c WHERE c.Moc_No = m.MOC_No) AS modeCount,
           ld.lastStatus AS lastSyncStatus, ld.lastTime AS lastSyncTime,
           ld.lastTaskNo AS lastSyncTaskNo,
           CASE WHEN ld.lastStatus = 2 THEN N'' ELSE ld.lastMessage END AS lastSyncErrorMsg
      FROM dbo.ST_MOC m
      LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
      LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No" +
      BsConsumeLastDownload.ApplySql;

        /// <summary>GET api/consume/terminals：终端列表。</summary>
        [HttpGet]
        [Route("terminals")]
        [BsRequire("consume:terminal:view")]
        public IHttpActionResult List(string areaNo = null, int? useType = null, string mocType = null,
            string keyword = null, bool? enabled = null, int? downloadStatus = null,
            int page = 1, int pageSize = 50)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 50);

            var db = OpenDb();
            var where = " WHERE m.System_No = 'SF'";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                where += " AND m.Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }
            if (useType.HasValue)
            {
                where += " AND m.KQ_UseType = @useType";
                parameters.Add(SqlSession.P("@useType", useType.Value));
            }
            if (!string.IsNullOrWhiteSpace(mocType))
            {
                where += " AND m.MOC_Type = @mocType";
                parameters.Add(SqlSession.P("@mocType", ConsumeRules.Trim(mocType)));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (m.MOC_No LIKE @key OR m.MOC_Name LIKE @key OR m.IP_Addr LIKE @key OR m.moc_sn LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (enabled.HasValue)
            {
                where += " AND ISNULL(x.Is_Enabled, 1) = @enabled";
                parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
            }
            if (downloadStatus.HasValue)
            {
                // 筛选与「下发状态」列同一口径：该终端两处台账里最近一次真实下发的状态；
                // 0=没有下发记录或待下发，1=下发中，2=成功，3=失败，5=待人工。
                where += " AND " + BsConsumeLastDownload.StatusScalar + " = @dl";
                parameters.Add(SqlSession.P("@dl", downloadStatus.Value));
            }

            var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC m LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No" + where,
                parameters.ToArray());
            // 排序改为“长度优先、再按值”，避免 CS 端 4 位旧编号（SF01）排在 SF1000 之后
            var items = db.Query<ConsumeTerminalRow>(SelectSql + where + @"
     ORDER BY LEN(m.MOC_No), m.MOC_No", parameters.ToArray());

            var list = items.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var sfModes = BsConsumeModeCatalog.Values(db);
            foreach (var item in list) FillDerived(item, sfModes);

            return BsApi.Ok(new
            {
                total,
                items = list,
                useTypes = UseTypes.Select(item => new { value = item.useType, label = item.label }),
                modeCapabilities = BsConsumeModeCatalog.Capabilities(db),
                modeOptions = BsConsumeModeCatalog.Options(db),
            });
        }

        /// <summary>GET api/consume/terminals/options：终端下拉（消费模式与生物识别页共用）。</summary>
        [HttpGet]
        [Route("terminals/options")]
        [BsRequire("consume:terminal:view", "consume:mode:view", "consume:biometric:view", "consume:dailyDish:view")]
        public IHttpActionResult Options(string areaNo = null, bool onlyEnabled = true, bool bioOnly = false)
        {
            var db = OpenDb();
            var where = " WHERE m.System_No = 'SF'";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                where += " AND m.Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }
            if (onlyEnabled) where += " AND ISNULL(x.Is_Enabled, 1) = 1";
            if (bioOnly) where += " AND ISNULL(m.KQ_UseType, 0) BETWEEN 2 AND 11";

            var items = db.Query<ConsumeTerminalRow>(SelectSql + where + " ORDER BY LEN(m.MOC_No), m.MOC_No", parameters.ToArray());
            return BsApi.Ok(new
            {
                items = items.Select(item => new
                {
                    mocNo = item.mocNo,
                    mocName = item.mocName,
                    areaNo = item.areaNo,
                    areaName = item.areaName,
                    consumeMode = item.consumeMode,
                    kqUseType = item.kqUseType,
                    enabled = item.enabled,
                    onlineStatus = item.onlineStatus,
                }),
            });
        }

        /// <summary>GET api/consume/mode-options：MODE_SF 模式目录，供流水筛选等页面共用。</summary>
        [HttpGet]
        [Route("mode-options")]
        [BsRequire("consume:record:view", "consume:mode:view", "consume:terminal:view", "consume:biometric:view")]
        public IHttpActionResult ModeOptions()
        {
            var db = OpenDb();
            return BsApi.Ok(new
            {
                options = BsConsumeModeCatalog.Options(db),
                capabilities = BsConsumeModeCatalog.Capabilities(db),
            });
        }

        /// <summary>GET api/consume/terminals/{mocNo}：终端详情，含扩展信息与引用摘要。</summary>
        [HttpGet]
        [Route("terminals/{mocNo}")]
        [BsRequire("consume:terminal:view")]
        public IHttpActionResult Detail(string mocNo = null)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var row = db.QuerySingle<ConsumeTerminalRow>(SelectSql + " WHERE m.MOC_No = @no", SqlSession.P("@no", no));
            if (row == null) return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在，可能已被他人删除");

            FillDerived(row, BsConsumeModeCatalog.Values(db));
            return BsApi.Ok(new
            {
                row,
                references = ConsumeRef.MocRefs(db, no),
                modeCount = row.modeCount,
                allowedModes = BsConsumeModeCatalog.AllowedModes(db, row.kqUseType),
                lastSync = db.QuerySingle<ConsumeSyncItemRow>(@"
    SELECT TOP 1 u.lastTaskNo AS taskNo, u.lastStatus AS status, u.lastTime AS finishTime, u.lastMessage AS errorMsg
      FROM (" + BsConsumeLastDownload.UnionSql.Replace("m.MOC_No", "@no") + @") u" +
      BsConsumeLastDownload.OrderSql, SqlSession.P("@no", no)),
            });
        }

        /// <summary>POST api/consume/terminals：新增终端。</summary>
        [HttpPost]
        [Route("terminals")]
        [BsRequire("consume:terminal:create")]
        public IHttpActionResult Create(ConsumeTerminalRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var db = OpenDb();
            var error = Validate(db, request, null, out var payload);
            if (error != null) return error;
            var data = payload;

            db.Begin();
            try
            {
                // 旧数据里有 SF01 这类 4 位编号，直接字符串 MAX 会取到 "SF01"，
                // 尾号算成 1 再 +1 就生成已存在的 SF0002，主键冲突。改为取数字尾号的最大值。
                // 现场库是 SQL Server 2008 R2，没有 TRY_CAST，用 NOT LIKE '%[^0-9]%' 过滤非数字尾号。
                var maxTail = db.Scalar(
                    "SELECT ISNULL(MAX(CASE WHEN SUBSTRING(MOC_No, 3, 10) NOT LIKE '%[^0-9]%' AND LEN(SUBSTRING(MOC_No, 3, 10)) > 0 THEN CAST(SUBSTRING(MOC_No, 3, 10) AS INT) END), 0) FROM dbo.ST_MOC WITH (UPDLOCK, HOLDLOCK) WHERE System_No = 'SF'");
                var next = Convert.ToInt32(maxTail) + 1;
                if (next > 9999)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40406", "终端编号已用尽（同子系统上限 9999）");
                }
                var mocNo = "SF" + next.ToString("0000", CultureInfo.InvariantCulture);

                db.Exec(@"INSERT INTO dbo.ST_MOC (MOC_No, MOC_Name, System_No, Area_No, MOC_Type, IP_Addr, Addr485, COM_No,
                                        Consume_Mode, Key_Type, Discount_Kind, Limit_Fund, Limit_Deal, Unit_Number, Unit, Unit_Price,
                                        Is_FirstInput, Is_Discount, Is_Correct, Is_UseSubsidy, Is_OrderCtrl, KQ_MocType, KQ_UseType,
                                        Telphone, Remark, Download_Status, moc_model, moc_sn)
    VALUES (@no, @name, 'SF', @area, @mocType, @ip, @addr, @com,
            @mode, @key, @discount, @limitFund, @limitDeal, @unitNumber, @unit, @unitPrice,
            @firstInput, @isDiscount, @isCorrect, @subsidy, @orderCtrl, @kqMocType, @useType,
            @tel, @remark, 0, @model, @sn)",
                    SqlSession.P("@no", mocNo),
                    SqlSession.P("@name", data.mocName),
                    SqlSession.P("@area", data.areaNo),
                    SqlSession.P("@mocType", data.mocType),
                    SqlSession.P("@ip", data.ipAddr),
                    SqlSession.P("@addr", data.addr485),
                    SqlSession.P("@com", data.comNo),
                    SqlSession.P("@mode", data.consumeMode),
                    SqlSession.P("@key", data.keyType > 0 ? (object)data.keyType : DBNull.Value),
                    SqlSession.P("@discount", data.discountKind > 0 ? (object)data.discountKind : DBNull.Value),
                    SqlSession.P("@limitFund", data.limitFund),
                    SqlSession.P("@limitDeal", data.limitDeal),
                    SqlSession.P("@unitNumber", data.unitNumber),
                    SqlSession.P("@unit", data.unit),
                    SqlSession.P("@unitPrice", data.unitPrice),
                    SqlSession.P("@firstInput", data.isFirstInput ? 1 : 0),
                    SqlSession.P("@isDiscount", data.isDiscount ? 1 : 0),
                    SqlSession.P("@isCorrect", data.isCorrect ? 1 : 0),
                    SqlSession.P("@subsidy", data.isUseSubsidy ? 1 : 0),
                    SqlSession.P("@orderCtrl", data.isOrderCtrl ? 1 : 0),
                    SqlSession.P("@kqMocType", data.kqMocType),
                    SqlSession.P("@useType", data.kqUseType),
                    SqlSession.P("@tel", data.telphone),
                    SqlSession.P("@remark", data.remark),
                    SqlSession.P("@model", data.mocModel),
                    SqlSession.P("@sn", data.mocSn));

                SaveExt(db, mocNo, request, CurrentUser);
                ConsumeLog.Write(db, "ST_MOC", mocNo, "CREATE", null, null,
                    $"新增终端 {mocNo} {data.mocName}（{data.ipAddr}{data.addr485}）", CurrentUser, ClientIp);
                db.Commit();

                BsAudit.Log("consume-terminal", "create", "terminal", mocNo, null, request);
                return BsApi.Ok(new { mocNo, mocName = data.mocName, allowedModes = BsConsumeModeCatalog.AllowedModes(db, data.kqUseType) });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/terminals/{mocNo}：修改终端。</summary>
        [HttpPut]
        [Route("terminals/{mocNo}")]
        [BsRequire("consume:terminal:update")]
        public IHttpActionResult Update(string mocNo, ConsumeTerminalRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(mocNo);

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeTerminalRow>(SelectSql + " WHERE m.MOC_No = @no", SqlSession.P("@no", no));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在，可能已被他人删除");

            var error = Validate(db, request, no, out var payload);
            if (error != null) return error;
            var data = payload;

            db.Begin();
            try
            {
                db.Exec(@"UPDATE dbo.ST_MOC
       SET MOC_Name = @name, Area_No = @area, MOC_Type = @mocType, IP_Addr = @ip, Addr485 = @addr, COM_No = @com,
           Consume_Mode = @mode, Key_Type = @key, Discount_Kind = @discount, Limit_Fund = @limitFund, Limit_Deal = @limitDeal,
           Unit_Number = @unitNumber, Unit = @unit, Unit_Price = @unitPrice, Is_FirstInput = @firstInput,
           Is_Discount = @isDiscount, Is_Correct = @isCorrect, Is_UseSubsidy = @subsidy, Is_OrderCtrl = @orderCtrl,
           KQ_MocType = @kqMocType, KQ_UseType = @useType, Telphone = @tel, Remark = @remark,
           moc_model = @model, moc_sn = @sn
     WHERE MOC_No = @no",
                    SqlSession.P("@name", data.mocName),
                    SqlSession.P("@area", data.areaNo),
                    SqlSession.P("@mocType", data.mocType),
                    SqlSession.P("@ip", data.ipAddr),
                    SqlSession.P("@addr", data.addr485),
                    SqlSession.P("@com", data.comNo),
                    SqlSession.P("@mode", data.consumeMode),
                    SqlSession.P("@key", data.keyType > 0 ? (object)data.keyType : DBNull.Value),
                    SqlSession.P("@discount", data.discountKind > 0 ? (object)data.discountKind : DBNull.Value),
                    SqlSession.P("@limitFund", data.limitFund),
                    SqlSession.P("@limitDeal", data.limitDeal),
                    SqlSession.P("@unitNumber", data.unitNumber),
                    SqlSession.P("@unit", data.unit),
                    SqlSession.P("@unitPrice", data.unitPrice),
                    SqlSession.P("@firstInput", data.isFirstInput ? 1 : 0),
                    SqlSession.P("@isDiscount", data.isDiscount ? 1 : 0),
                    SqlSession.P("@isCorrect", data.isCorrect ? 1 : 0),
                    SqlSession.P("@subsidy", data.isUseSubsidy ? 1 : 0),
                    SqlSession.P("@orderCtrl", data.isOrderCtrl ? 1 : 0),
                    SqlSession.P("@kqMocType", data.kqMocType),
                    SqlSession.P("@useType", data.kqUseType),
                    SqlSession.P("@tel", data.telphone),
                    SqlSession.P("@remark", data.remark),
                    SqlSession.P("@model", data.mocModel),
                    SqlSession.P("@sn", data.mocSn),
                    SqlSession.P("@no", no));

                SaveExt(db, no, request, CurrentUser);

                if (!string.Equals(current.mocName, data.mocName, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "ST_MOC", no, "UPDATE", "MOC_Name", current.mocName, data.mocName, CurrentUser, ClientIp);
                if (!string.Equals(ConsumeRules.Trim(current.areaNo), ConsumeRules.Trim(data.areaNo), StringComparison.Ordinal))
                    ConsumeLog.Write(db, "ST_MOC", no, "UPDATE", "Area_No", current.areaNo, data.areaNo, CurrentUser, ClientIp);
                if (current.consumeMode != data.consumeMode)
                    ConsumeLog.Write(db, "ST_MOC", no, "UPDATE", "Consume_Mode",
                        current.consumeMode.ToString(CultureInfo.InvariantCulture), data.consumeMode.ToString(CultureInfo.InvariantCulture),
                        CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            // 食堂或接入方式变更后必须重新下发（文档 V1112）
            var areasChanged = !string.Equals(ConsumeRules.Trim(current.areaNo), ConsumeRules.Trim(data.areaNo), StringComparison.Ordinal);
            var addrChanged = current.kqMocType != data.kqMocType
                              || !string.Equals(ConsumeRules.Trim(current.ipAddr), ConsumeRules.Trim(data.ipAddr), StringComparison.Ordinal)
                              || !string.Equals(ConsumeRules.Trim(current.addr485), ConsumeRules.Trim(data.addr485), StringComparison.Ordinal)
                              || !string.Equals(ConsumeRules.Trim(current.comNo), ConsumeRules.Trim(data.comNo), StringComparison.Ordinal);
            var taskNo = areasChanged || addrChanged
                ? ConsumeSync.CreateTask(db, ConsumeSync.TypeTerminal, "ST_MOC", no, new[] { no }, CurrentUser, "接入参数或所属食堂变更，需重新下发")
                : null;

            BsAudit.Log("consume-terminal", "update", "terminal", no, current, request);
            return BsApi.Ok(new
            {
                mocNo = no,
                syncTaskNo = taskNo,
                hint = taskNo == null ? null : "食堂或接入方式已变更，已自动排入下发队列",
            });
        }

        /// <summary>PATCH api/consume/terminals/{mocNo}/status：启用或停用终端。</summary>
        [HttpPatch]
        [Route("terminals/{mocNo}/status")]
        [BsRequire("consume:terminal:update")]
        public IHttpActionResult SetStatus(string mocNo, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(mocNo);

            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE MOC_No = @no AND System_No = 'SF'",
                SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在，可能已被他人删除");

            db.Begin();
            try
            {
                // BS_MocExt 可能还没有该终端的记录（CS 新建的终端），先补一条再更新
                db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.BS_MocExt WHERE MOC_No = @no)
        UPDATE dbo.BS_MocExt SET Is_Enabled = @enabled, Update_User = @user, Update_Time = GETDATE() WHERE MOC_No = @no
    ELSE
        INSERT INTO dbo.BS_MocExt (MOC_No, Is_Enabled, Online_Status, Sync_Policy, Sync_Lock, Update_User, Update_Time)
        VALUES (@no, @enabled, 0, 0, 0, @user, GETDATE())",
                    SqlSession.P("@no", no),
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0),
                    SqlSession.P("@user", ConsumeRules.CutDb(CurrentUser, 20)));

                ConsumeLog.Write(db, "BS_MocExt", no, "STATUS", "Is_Enabled",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-terminal", request.Enabled ? "enable" : "disable", "terminal", no, null, null);
            return BsApi.Ok(new { mocNo = no, enabled = request.Enabled });
        }

        /// <summary>DELETE api/consume/terminals/{mocNo}：删除终端，被流水或配置引用时拒绝。</summary>
        [HttpDelete]
        [Route("terminals/{mocNo}")]
        [BsRequire("consume:terminal:delete")]
        public IHttpActionResult Delete(string mocNo)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeTerminalRow>(
                    "SELECT MOC_No AS mocNo, MOC_Name AS mocName FROM dbo.ST_MOC WITH (UPDLOCK) WHERE MOC_No = @no AND System_No = 'SF'",
                    SqlSession.P("@no", no));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.MocRefs(db, no);
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403", $"该终端被 {string.Join("、", refs)} 引用，不能删除；如需下线请改为停用");
                }

                db.Exec("DELETE FROM dbo.SF_MocConsumeMode WHERE Moc_No = @no", SqlSession.P("@no", no));
                db.Exec("DELETE FROM dbo.BS_MocExt WHERE MOC_No = @no", SqlSession.P("@no", no));
                db.Exec("DELETE FROM dbo.ST_MOC WHERE MOC_No = @no", SqlSession.P("@no", no));

                ConsumeLog.Write(db, "ST_MOC", no, "DELETE", null, current.mocName, null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-terminal", "delete", "terminal", no, null, null);
            return BsApi.Ok(new { mocNo = no });
        }

        /* ---------------- 下发任务 ---------------- */

        /// <summary>POST api/consume/terminals/sync：批量下发，返回任务编号。</summary>
        [HttpPost]
        [Route("terminals/sync")]
        [BsRequire("consume:terminal:sync")]
        public IHttpActionResult Sync(ConsumeSyncRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var mocNos = (request.MocNos ?? new List<string>()).Select(ConsumeRules.Trim)
                .Where(no => no.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (mocNos.Count == 0 && string.IsNullOrWhiteSpace(request.AreaNo))
                return BsApi.BadRequest("请选择需要下发的终端，或指定食堂");

            var db = OpenDb();
            var targets = mocNos.Count > 0 ? mocNos : ConsumeSync.TargetMocs(db, request.AreaNo);
            if (targets.Count == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "没有可下发的终端");

            var valid = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE System_No = 'SF' AND MOC_No IN ('" +
                                     string.Join("','", targets.Select(no => no.Replace("'", "''"))) + "')");
            if (valid == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "所选终端不存在或不属于消费子系统");

            var syncType = string.IsNullOrWhiteSpace(request.SyncType) ? ConsumeSync.TypeTerminal : ConsumeRules.Trim(request.SyncType);
            // TERMINAL 由 BS 自己按 ConsumeAndSvr 协议下发（与端机状态“下传参数”同一条指令），
            // 不依赖 Sync.Service.Url；其他资料类型仍只登记任务，交给外部通讯服务/人工处理。
            var direct = string.Equals(syncType, ConsumeSync.TypeTerminal, StringComparison.OrdinalIgnoreCase);
            var taskNo = ConsumeSync.CreateTask(db, syncType, "ST_MOC", request.AreaNo ?? "batch", targets, CurrentUser,
                request.Remark ?? "手动下发终端参数", direct);

            BsAudit.Log("consume-terminal", "sync", "terminal", taskNo, null, new { targets = targets.Count });
            var createdStatus = db.ScalarInt("SELECT CONVERT(int, Status) FROM dbo.BS_TerminalSyncTask WHERE Task_No = @no",
                SqlSession.P("@no", taskNo));
            if (direct) ConsumeSyncExecutor.Start(taskNo);
            return BsApi.Ok(new
            {
                taskNo,
                mocTotal = targets.Count,
                status = direct ? 1 : createdStatus,
                message = direct
                    ? "下发任务已创建并正在执行，可在任务详情查看逐台结果"
                    : "下发任务已创建；该资料类型需由外部通讯服务或人工下发",
            });
        }

        /// <summary>POST api/consume/terminals/batch-update：按食堂或机型批量设参数。</summary>
        [HttpPost]
        [Route("terminals/batch-update")]
        [BsRequire("consume:terminal:update")]
        public IHttpActionResult BatchUpdate(ConsumeTerminalBatchRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var areaNo = ConsumeRules.Trim(request.AreaNo);
            if (areaNo.Length == 0 && !request.UseType.HasValue)
                return BsApi.BadRequest("请指定食堂（场所）或机型作为批量范围");
            if (request.UseType.HasValue && (request.UseType.Value < 1 || request.UseType.Value > 11))
                return BsApi.BadRequest("机型取值不合法");

            var db = OpenDb();
            var filter = string.Empty;
            var scopeParams = new List<SqlParameter>();
            if (areaNo.Length > 0)
            {
                filter += " AND Area_No = @area";
                scopeParams.Add(SqlSession.P("@area", areaNo));
            }
            if (request.UseType.HasValue)
            {
                filter += " AND KQ_UseType = @useType";
                scopeParams.Add(SqlSession.P("@useType", request.UseType.Value));
            }
            var targets = db.Query<ConsumeTerminalRow>(
                "SELECT MOC_No AS mocNo, KQ_UseType AS kqUseType FROM dbo.ST_MOC WHERE System_No = 'SF'" + filter,
                scopeParams.ToArray());
            if (targets.Count == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "没有符合条件的终端");

            var sets = new List<string>();
            var updateParams = new List<SqlParameter>(scopeParams);
            Action<string, object> set = (column, value) =>
            {
                sets.Add(column + " = @" + column);
                updateParams.Add(SqlSession.P("@" + column, value));
            };

            if (request.ConsumeMode.HasValue)
            {
                if (targets.Any(item => !BsConsumeModeCatalog.AllowedModes(db, item.kqUseType).Contains(request.ConsumeMode.Value)))
                    return BsApi.Fail((HttpStatusCode)409, "40406", "所选范围内有机型不支持该消费模式或该模式不在 MODE_SF 中");
                set("Consume_Mode", request.ConsumeMode.Value);
            }
            if (request.KeyType.HasValue)
            {
                if (request.KeyType.Value > 0 &&
                    db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_KeyType WHERE Key_Type = @key",
                        SqlSession.P("@key", request.KeyType.Value)) == 0)
                    return BsApi.BadRequest($"键值组 {request.KeyType.Value} 不存在");
                set("Key_Type", request.KeyType.Value > 0 ? request.KeyType.Value : (object)DBNull.Value);
            }
            if (request.DiscountKind.HasValue)
            {
                if (request.DiscountKind.Value > 0 &&
                    db.ScalarInt("SELECT COUNT(1) FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind",
                        SqlSession.P("@kind", request.DiscountKind.Value)) == 0)
                    return BsApi.BadRequest($"打折方案 {request.DiscountKind.Value} 不存在");
                set("Discount_Kind", request.DiscountKind.Value > 0 ? request.DiscountKind.Value : (object)DBNull.Value);
            }
            if (request.LimitFund.HasValue)
            {
                if (request.LimitFund.Value < 0m || request.LimitFund.Value > 99999m)
                    return BsApi.BadRequest("单笔限额必须在 0 到 99999 之间");
                set("Limit_Fund", request.LimitFund.Value);
            }
            if (request.LimitDeal.HasValue)
            {
                if (request.LimitDeal.Value <= 0) return BsApi.BadRequest("脱机限定份数必须大于 0");
                set("Limit_Deal", request.LimitDeal.Value);
            }
            if (request.IsFirstInput.HasValue) set("Is_FirstInput", request.IsFirstInput.Value ? 1 : 0);
            if (request.IsDiscount.HasValue) set("Is_Discount", request.IsDiscount.Value ? 1 : 0);
            if (request.IsCorrect.HasValue) set("Is_Correct", request.IsCorrect.Value ? 1 : 0);
            if (request.IsUseSubsidy.HasValue) set("Is_UseSubsidy", request.IsUseSubsidy.Value ? 1 : 0);
            if (request.IsOrderCtrl.HasValue) set("Is_OrderCtrl", request.IsOrderCtrl.Value ? 1 : 0);
            if (sets.Count == 0) return BsApi.BadRequest("没有需要修改的参数");

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.ST_MOC SET " + string.Join(", ", sets) + " WHERE System_No = 'SF'" + filter,
                    updateParams.ToArray());
                // Action_Type 受 CK_BS_CBasicLog_Action 约束，只允许 CREATE/UPDATE/DELETE/STATUS/SYNC/IMPORT；
                // 早先写 "BATCH" 会触发 CHECK 约束异常，整批修改回滚（前端看到 50001）。
                ConsumeLog.WriteSummary(db, "ST_MOC", areaNo.Length > 0 ? areaNo : "batch", "UPDATE",
                    $"批量修改 {targets.Count} 台终端参数", CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeTerminal, "ST_MOC",
                areaNo.Length > 0 ? areaNo : "batch", targets.Select(item => item.mocNo ?? string.Empty).ToArray(), CurrentUser,
                "批量修改终端参数");
            BsAudit.Log("consume-terminal", "batch-update", "terminal", taskNo, null, new { affected = targets.Count });
            return BsApi.Ok(new { affected = targets.Count, syncTaskNo = taskNo });
        }

        /// <summary>GET api/consume/sync-tasks/{taskNo}：任务详情与逐台结果。</summary>
        [HttpGet]
        [Route("sync-tasks/{taskNo}")]
        [BsRequire("consume:terminal:sync")]
        public IHttpActionResult TaskDetail(string taskNo = null)
        {
            var no = ConsumeRules.Trim(taskNo);
            var db = OpenDb();
            var task = db.QuerySingle<ConsumeSyncTaskRow>(@"
    SELECT Task_No AS taskNo, Sync_Type AS syncType, Source_Table AS sourceTable, Source_Key AS sourceKey,
           Moc_Total AS mocTotal, Success_Count AS successCount, Fail_Count AS failCount, Status AS status,
           Create_User AS createUser, Create_Time AS createTime, Finish_Time AS finishTime, Remark AS remark
      FROM dbo.BS_TerminalSyncTask WHERE Task_No = @no", SqlSession.P("@no", no));
            if (task == null) return BsApi.Fail((HttpStatusCode)404, "40404", "下发任务不存在");

            var items = db.Query<ConsumeSyncItemRow>(@"
    SELECT i.Item_ID AS itemId, i.MOC_No AS mocNo, m.MOC_Name AS mocName, i.Status AS status, i.Retry_Count AS retryCount,
           i.Start_Time AS startTime, i.Finish_Time AS finishTime, i.Cost_Ms AS costMs,
           i.Error_Code AS errorCode, i.Error_Msg AS errorMsg
      FROM dbo.BS_TerminalSyncItem i
      LEFT JOIN dbo.ST_MOC m ON m.MOC_No = i.MOC_No
     WHERE i.Task_No = @no ORDER BY i.Item_ID", SqlSession.P("@no", no));

            return BsApi.Ok(new
            {
                task,
                items,
                statusText = SyncStatusText(task.status),
                canRetry = items.Any(item => item.status == 3 || item.status == 5),
            });
        }

        /// <summary>POST api/consume/sync-tasks/{taskNo}/retry：失败明细重置为待下发。</summary>
        [HttpPost]
        [Route("sync-tasks/{taskNo}/retry")]
        [BsRequire("consume:terminal:sync")]
        public IHttpActionResult Retry(string taskNo)
        {
            var no = ConsumeRules.Trim(taskNo);
            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_TerminalSyncTask WHERE Task_No = @no",
                SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "下发任务不存在");
            var syncType = db.Scalar("SELECT Sync_Type FROM dbo.BS_TerminalSyncTask WHERE Task_No = @no",
                SqlSession.P("@no", no)) as string;

            db.Begin();
            try
            {
                // 只允许 3 失败 / 5 待人工 重试，且单台重试次数不超过 3 次
                var affected = db.Exec(@"
    UPDATE dbo.BS_TerminalSyncItem
       SET Status = 0, Error_Code = NULL, Error_Msg = NULL, Retry_Count = Retry_Count + 1
     WHERE Task_No = @no AND Status IN (3, 5) AND Retry_Count < 3", SqlSession.P("@no", no));

                db.Exec(@"
    UPDATE dbo.BS_TerminalSyncTask
       SET Status = CASE WHEN @affected > 0 THEN 0 ELSE Status END,
           Finish_Time = CASE WHEN @affected > 0 THEN NULL ELSE Finish_Time END
     WHERE Task_No = @no", SqlSession.P("@no", no), SqlSession.P("@affected", affected));

                ConsumeLog.Write(db, "BS_TerminalSyncTask", no, "SYNC", null, null, $"重试 {affected} 台",
                    CurrentUser, ClientIp);
                db.Commit();

                // TERMINAL 任务的重试不再只是改状态：失败/待人工明细重新进入真实下发链路。
                var direct = string.Equals(syncType, ConsumeSync.TypeTerminal, StringComparison.OrdinalIgnoreCase);
                if (direct && affected > 0) ConsumeSyncExecutor.Start(no);

                BsAudit.Log("consume-terminal", "retry", "synctask", no, null, new { affected });
                return BsApi.Ok(new
                {
                    taskNo = no,
                    retried = affected,
                    message = direct && affected > 0 ? "失败明细已重新下发" : "失败明细已重置为待下发",
                });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /* ---------------- 内部实现 ---------------- */

        private static void SaveExt(SqlSession db, string mocNo, ConsumeTerminalRequest request, string userNo)
        {
            db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.BS_MocExt WHERE MOC_No = @no)
        UPDATE dbo.BS_MocExt
           SET Is_Enabled = @enabled, Sync_Policy = @policy, Sync_Interval = @interval,
               Fw_Version = @fw, Face_Capacity = @capacity, BS_Remark = @remark, Update_User = @user, Update_Time = GETDATE()
         WHERE MOC_No = @no
    ELSE
        INSERT INTO dbo.BS_MocExt (MOC_No, Is_Enabled, Online_Status, Fw_Version, Face_Capacity, Sync_Policy, Sync_Interval,
                                   Sync_Lock, BS_Remark, Update_User, Update_Time)
        VALUES (@no, @enabled, 0, @fw, @capacity, @policy, @interval, 0, @remark, @user, GETDATE())",
                SqlSession.P("@no", mocNo),
                SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                SqlSession.P("@policy", request.SyncPolicy ?? 0),
                SqlSession.P("@interval", request.SyncInterval),
                SqlSession.P("@fw", ConsumeRules.CutDb(request.FwVersion, 30)),
                SqlSession.P("@capacity", request.FaceCapacity),
                SqlSession.P("@remark", ConsumeRules.CutDb(request.BsRemark, 200)),
                SqlSession.P("@user", ConsumeRules.CutDb(userNo, 20)));
        }

        /// <summary>终端校验：必填 → 格式 → 唯一性 → 机型能力（文档 V1101–V1110）。</summary>
        private static IHttpActionResult Validate(SqlSession db, ConsumeTerminalRequest request, string mocNo,
            out ConsumeTerminalPayload payload)
        {
            payload = null;
            var name = ConsumeRules.TrimName(request.MocName);
            if (name.Length == 0) return BsApi.BadRequest("终端名称不能为空");
            // ST_MOC.MOC_Name 为 varchar(20)，按字节计长，中文占 2 字节
            if (ConsumeRules.DbLen(name) > 20) return BsApi.BadRequest("终端名称不得超过 20 个字符（中文按 2 字符计）");

            var areaNo = ConsumeRules.Trim(request.AreaNo);
            if (areaNo.Length == 0) return BsApi.BadRequest("请选择所属食堂（场所）");
            var areaExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Area WHERE Area_No = @no AND ISNULL(BS_Is_Enable, 1) = 1",
                SqlSession.P("@no", areaNo)) > 0;
            if (!areaExists) return BsApi.BadRequest($"食堂（场所）{areaNo} 不存在或已停用，请重新选择");

            var kqMocType = request.KqMocType ?? 1;
            if (kqMocType != 1 && kqMocType != 2) return BsApi.BadRequest("接入方式只能是 1 IP 或 2 485");
            var ipAddr = ConsumeRules.Trim(request.IpAddr);
            var addr485 = ConsumeRules.Trim(request.Addr485);
            var comNo = ConsumeRules.CutDb(request.ComNo, 6);
            if (kqMocType == 1)
            {
                if (ipAddr.Length == 0) return BsApi.BadRequest("接入方式为 IP 时必须填写 IP 地址");
                if (!IsValidIp(ipAddr)) return BsApi.BadRequest("IP 地址格式不正确，应为 4 段数字，例如 192.168.1.10");
            }
            else
            {
                if (addr485.Length == 0) return BsApi.BadRequest("接入方式为 485 时必须填写硬件机号");
                if (addr485.Length > 3 || !addr485.All(char.IsDigit))
                    return BsApi.BadRequest("485 硬件机号必须是 1 到 3 位数字");
            }

            var useType = request.KqUseType;
            if (useType < 0 || useType > 11) return BsApi.BadRequest("机型取值不合法，请从下拉中选择");
            var mocSn = ConsumeRules.CutDb(request.MocSn, 72);
            if (useType >= 2 && useType <= 11 && mocSn.Length == 0)
                return BsApi.BadRequest("人脸、指纹、掌静脉机型必须填写设备序列号");

            var allowed = BsConsumeModeCatalog.AllowedModes(db, useType);
            if (!allowed.Contains(request.ConsumeMode))
                return BsApi.Fail((HttpStatusCode)409, "40406",
                    $"机型“{UseTypeLabel(useType)}”不支持消费模式 {request.ConsumeMode}，可选：{string.Join("/", allowed)}");

            var keyType = request.KeyType ?? 0;
            if (request.ConsumeMode == 2)
            {
                if (keyType <= 0) return BsApi.BadRequest("消费模式为键值时，必须选择键值组");
                var keyExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_KeyType WHERE Key_Type = @key",
                    SqlSession.P("@key", keyType)) > 0;
                if (!keyExists) return BsApi.BadRequest($"键值组 {keyType} 不存在，请先在键值设置中维护");
            }

            var discountKind = request.DiscountKind ?? 0;
            if (discountKind > 0)
            {
                var discountExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind",
                    SqlSession.P("@kind", discountKind)) > 0;
                if (!discountExists) return BsApi.BadRequest($"打折方案 {discountKind} 不存在，请重新选择");
            }

            var limitFund = request.LimitFund ?? 99999m;
            if (limitFund < 0m || limitFund > 99999m) return BsApi.BadRequest("单笔限额必须在 0 到 99999 之间");
            var limitDeal = request.LimitDeal ?? 1;
            if (limitDeal <= 0) return BsApi.BadRequest("脱机限定份数必须大于 0");

            var duplicateName = mocNo == null
                ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE System_No = 'SF' AND REPLACE(RTRIM(LTRIM(MOC_Name)), N' ', N'') = @name",
                    SqlSession.P("@name", name.Replace(" ", string.Empty)))
                : db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE System_No = 'SF' AND MOC_No <> @no AND REPLACE(RTRIM(LTRIM(MOC_Name)), N' ', N'') = @name",
                    SqlSession.P("@no", mocNo), SqlSession.P("@name", name.Replace(" ", string.Empty)));
            if (duplicateName > 0) return BsApi.Fail((HttpStatusCode)400, "40402", $"终端名称“{name}”已存在，请换一个名称");

            if (addr485.Length > 0)
            {
                var duplicate485 = mocNo == null
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE KQ_MocType = 2 AND Addr485 = @addr AND COM_No = @com",
                        SqlSession.P("@addr", addr485), SqlSession.P("@com", comNo))
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE KQ_MocType = 2 AND Addr485 = @addr AND COM_No = @com AND MOC_No <> @no",
                        SqlSession.P("@addr", addr485), SqlSession.P("@com", comNo), SqlSession.P("@no", mocNo));
                if (duplicate485 > 0) return BsApi.Fail((HttpStatusCode)400, "40402", $"485 硬件机号 {addr485} 在同一通讯链路（串口 {comNo}）内已存在");
            }

            if (ipAddr.Length > 0)
            {
                var duplicateIp = mocNo == null
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE IP_Addr = @ip", SqlSession.P("@ip", ipAddr))
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE IP_Addr = @ip AND MOC_No <> @no",
                        SqlSession.P("@ip", ipAddr), SqlSession.P("@no", mocNo));
                if (duplicateIp > 0) return BsApi.Fail((HttpStatusCode)400, "40402", $"IP 地址 {ipAddr} 已被其它终端占用，请换一个地址");
            }

            if (mocSn.Length > 0)
            {
                var duplicateSn = mocNo == null
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE KQ_UseType = @useType AND moc_sn = @sn",
                        SqlSession.P("@useType", useType), SqlSession.P("@sn", mocSn))
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE KQ_UseType = @useType AND moc_sn = @sn AND MOC_No <> @no",
                        SqlSession.P("@useType", useType), SqlSession.P("@sn", mocSn), SqlSession.P("@no", mocNo));
                if (duplicateSn > 0) return BsApi.Fail((HttpStatusCode)400, "40402", $"序列号 {mocSn} 已在同型号终端中使用");
            }

            payload = new ConsumeTerminalPayload
            {
                mocName = name,
                areaNo = areaNo,
                mocType = ConsumeRules.CutDb(request.MocType, 10).Length == 0 ? "MOC" : ConsumeRules.CutDb(request.MocType, 10),
                ipAddr = ipAddr,
                addr485 = addr485,
                comNo = comNo,
                consumeMode = request.ConsumeMode,
                keyType = keyType,
                discountKind = discountKind,
                limitFund = limitFund,
                limitDeal = limitDeal,
                unitNumber = request.UnitNumber ?? 0,
                unit = request.Unit ?? 0,
                unitPrice = request.UnitPrice ?? 0m,
                isFirstInput = request.IsFirstInput,
                isDiscount = request.IsDiscount ?? true,
                isCorrect = request.IsCorrect ?? true,
                isUseSubsidy = request.IsUseSubsidy ?? true,
                isOrderCtrl = request.IsOrderCtrl,
                kqMocType = kqMocType,
                kqUseType = useType,
                telphone = ConsumeRules.CutDb(request.Telphone, 35),
                remark = ConsumeRules.CutDb(request.Remark, 50),
                mocModel = ConsumeRules.CutDb(request.MocModel, 50),
                mocSn = mocSn,
            };
            return null;
        }

        private static string UseTypeLabel(int useType)
        {
            return ConsumeMoc.Label(useType);
        }

        private static bool IsValidIp(string value)
        {
            var parts = value.Split('.');
            if (parts.Length != 4) return false;
            foreach (var part in parts)
            {
                if (part.Length == 0 || part.Length > 3) return false;
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return false;
                if (number < 0 || number > 255) return false;
            }
            return true;
        }

        private static void FillDerived(ConsumeTerminalRow row, int[] sfModes)
        {
            row.useTypeLabel = UseTypeLabel(row.kqUseType);
            row.accessText = !string.IsNullOrWhiteSpace(row.ipAddr) ? row.ipAddr : ("485:" + (row.addr485 ?? "-"));
            row.allowedModes = string.Join("/", ConsumeMoc.AllowedModes(row.kqUseType).Where(sfModes.Contains));
            row.commStatusText = row.commStatus == 1 ? "联机" : "脱机";
            row.busyText = MocJob.IsBusy(row.commContent) ? "CS 端操作中" : null;
            // 页面“下发状态”显示本页最近一次 TERMINAL 下发任务的真实结果，
            // 不再用 ST_MOC.Download_Status（只记成功、多个模块共用、失败/进行中不可见）。
            row.lastSyncText = row.lastSyncStatus == null ? "未下发" : SyncStatusText(row.lastSyncStatus.Value);
        }

        private static string SyncStatusText(int status)
        {
            switch (status)
            {
                case 0: return "待下发";
                case 1: return "下发中";
                case 2: return "成功";
                case 3: return "失败";
                case 4: return "已取消";
                default: return "待人工";
            }
        }
    }

    public class ConsumeTerminalRow
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string systemNo { get; set; }
        public string areaNo { get; set; }
        public string areaName { get; set; }
        public string mocType { get; set; }
        public string ipAddr { get; set; }
        public string addr485 { get; set; }
        public string comNo { get; set; }
        public byte consumeMode { get; set; }
        public int keyType { get; set; }
        public int discountKind { get; set; }
        public decimal limitFund { get; set; }
        public int limitDeal { get; set; }
        public int unitNumber { get; set; }
        public byte unit { get; set; }
        public decimal unitPrice { get; set; }
        public bool isFirstInput { get; set; }
        public bool isDiscount { get; set; }
        public bool isCorrect { get; set; }
        public bool isUseSubsidy { get; set; }
        public bool isOrderCtrl { get; set; }
        public byte kqMocType { get; set; }
        public int kqUseType { get; set; }
        public string telphone { get; set; }
        public string remark { get; set; }
        public byte downloadStatus { get; set; }
        public DateTime? downloadTime { get; set; }
        public DateTime? nameDownTime { get; set; }
        /// <summary>本页最近一次 TERMINAL 下发任务明细，替代共用且只记成功的 Download_Status。</summary>
        public int? lastSyncStatus { get; set; }
        public DateTime? lastSyncTime { get; set; }
        public string lastSyncTaskNo { get; set; }
        public string lastSyncErrorMsg { get; set; }
        public string lastSyncText { get; set; }
        public bool useKqServer { get; set; }
        public string mocModel { get; set; }
        public string mocSn { get; set; }
        public bool enabled { get; set; }
        public int onlineStatus { get; set; }
        public DateTime? lastHeartbeat { get; set; }
        public string fwVersion { get; set; }
        public int? faceCapacity { get; set; }
        public int? faceCount { get; set; }
        public int syncPolicy { get; set; }
        public int? syncInterval { get; set; }
        public string bsRemark { get; set; }
        public int modeCount { get; set; }
        public string useTypeLabel { get; set; }
        public string accessText { get; set; }
        public string allowedModes { get; set; }
        public int commStatus { get; set; }
        public string commStatusText { get; set; }
        public string commContent { get; set; }
        public string busyText { get; set; }
    }

    public class ConsumeTerminalPayload
    {
        public string mocName { get; set; } = string.Empty;
        public string areaNo { get; set; } = string.Empty;
        public string mocType { get; set; } = "MOC";
        public string ipAddr { get; set; } = string.Empty;
        public string addr485 { get; set; } = string.Empty;
        public string comNo { get; set; } = string.Empty;
        public byte consumeMode { get; set; }
        public int keyType { get; set; }
        public int discountKind { get; set; }
        public decimal limitFund { get; set; }
        public int limitDeal { get; set; }
        public int unitNumber { get; set; }
        public byte unit { get; set; }
        public decimal unitPrice { get; set; }
        public bool isFirstInput { get; set; }
        public bool isDiscount { get; set; }
        public bool isCorrect { get; set; }
        public bool isUseSubsidy { get; set; }
        public bool isOrderCtrl { get; set; }
        public byte kqMocType { get; set; }
        public int kqUseType { get; set; }
        public string telphone { get; set; } = string.Empty;
        public string remark { get; set; } = string.Empty;
        public string mocModel { get; set; } = string.Empty;
        public string mocSn { get; set; } = string.Empty;
    }

    public class ConsumeTerminalRequest
    {
        public string MocName { get; set; }
        public string AreaNo { get; set; }
        public string MocType { get; set; }
        public string IpAddr { get; set; }
        public string Addr485 { get; set; }
        public string ComNo { get; set; }
        public byte ConsumeMode { get; set; }
        public int? KeyType { get; set; }
        public int? DiscountKind { get; set; }
        public decimal? LimitFund { get; set; }
        public int? LimitDeal { get; set; }
        public int? UnitNumber { get; set; }
        public byte? Unit { get; set; }
        public decimal? UnitPrice { get; set; }
        public bool IsFirstInput { get; set; }
        public bool? IsDiscount { get; set; }
        public bool? IsCorrect { get; set; }
        public bool? IsUseSubsidy { get; set; }
        public bool IsOrderCtrl { get; set; }
        public byte? KqMocType { get; set; }
        public int KqUseType { get; set; }
        public string Telphone { get; set; }
        public string Remark { get; set; }
        public string MocModel { get; set; }
        public string MocSn { get; set; }
        public bool? Enabled { get; set; }
        public int? SyncPolicy { get; set; }
        public int? SyncInterval { get; set; }
        public string FwVersion { get; set; }
        public int? FaceCapacity { get; set; }
        public string BsRemark { get; set; }
    }

    public class ConsumeSyncTaskRow
    {
        public string taskNo { get; set; }
        public string syncType { get; set; }
        public string sourceTable { get; set; }
        public string sourceKey { get; set; }
        public int mocTotal { get; set; }
        public int successCount { get; set; }
        public int failCount { get; set; }
        public int status { get; set; }
        public string createUser { get; set; }
        public DateTime? createTime { get; set; }
        public DateTime? finishTime { get; set; }
        public string remark { get; set; }
    }

    public class ConsumeSyncItemRow
    {
        public long itemId { get; set; }
        public string taskNo { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public int status { get; set; }
        public int retryCount { get; set; }
        public DateTime? startTime { get; set; }
        public DateTime? finishTime { get; set; }
        public int? costMs { get; set; }
        public string errorCode { get; set; }
        public string errorMsg { get; set; }
    }

    public class ConsumeTerminalBatchRequest
    {
        public string AreaNo { get; set; }
        public int? UseType { get; set; }
        public byte? ConsumeMode { get; set; }
        public int? KeyType { get; set; }
        public int? DiscountKind { get; set; }
        public decimal? LimitFund { get; set; }
        public int? LimitDeal { get; set; }
        public bool? IsFirstInput { get; set; }
        public bool? IsDiscount { get; set; }
        public bool? IsCorrect { get; set; }
        public bool? IsUseSubsidy { get; set; }
        public bool? IsOrderCtrl { get; set; }
    }

    public class ConsumeSyncRequest
    {
        public List<string> MocNos { get; set; }
        public string AreaNo { get; set; }
        public string SyncType { get; set; }
        public string Remark { get; set; }
    }
}
