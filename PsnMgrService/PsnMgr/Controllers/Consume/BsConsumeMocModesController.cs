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
    /// 餐别消费模式设置：SF_MocConsumeMode（终端 × 餐别 × 模式）。
    /// CS 界面有折扣率输入但表里没有对应列，本期由 BS_MocModeExt 承载（文档 G07），
    /// 限次与限额留空表示继承餐别值，因此扩展表的两列可空。
    /// </summary>
    [RoutePrefix("api/consume/moc-modes")]
    public class BsConsumeMocModesController : BsConsumeControllerBase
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

        private const string SelectSql = @"
    SELECT m.ID_KEY AS idKey, m.Moc_No AS mocNo, t.MOC_Name AS mocName, t.Area_No AS areaNo,
           m.Repast_No AS repastNo, r.Repast_Name AS repastName, r.Bgn_Time AS bgnTime, r.End_Time AS endTime,
           r.Price AS repastPrice, r.limit_times AS repastLimitTimes, r.limit_funds AS repastLimitFunds,
           ISNULL(t.Consume_Mode, 1) AS defaultMode, ISNULL(t.KQ_UseType, 0) AS useType,
           m.Consume_Mode AS consumeMode, m.Remark AS remark,
           e.Discount_Rate AS discountRate, e.Limit_Times AS limitTimes, e.Limit_Fund AS limitFund,
           e.Update_Time AS updateTime
      FROM dbo.SF_MocConsumeMode m
      LEFT JOIN dbo.ST_MOC t ON t.MOC_No = m.Moc_No
      LEFT JOIN dbo.SF_Repast r ON r.Repast_No = m.Repast_No
      LEFT JOIN dbo.BS_MocModeExt e ON e.ID_KEY = m.ID_KEY";

        /// <summary>GET api/consume/moc-modes：列表，支持终端与餐别筛选。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:mode:view")]
        public IHttpActionResult List(string mocNo = null, string repastNo = null, string areaNo = null)
        {
            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(mocNo))
            {
                where += " AND m.Moc_No = @moc";
                parameters.Add(SqlSession.P("@moc", ConsumeRules.Trim(mocNo)));
            }
            if (!string.IsNullOrWhiteSpace(repastNo))
            {
                where += " AND m.Repast_No = @repast";
                parameters.Add(SqlSession.P("@repast", ConsumeRules.Trim(repastNo)));
            }
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                where += " AND t.Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }

            var items = db.Query<ConsumeMocModeRow>(SelectSql + where + " ORDER BY m.Moc_No, m.Repast_No", parameters.ToArray());
            foreach (var item in items)
            {
                item.bgnTime = ConsumeRules.NormTime(item.bgnTime);
                item.endTime = ConsumeRules.NormTime(item.endTime);
                item.limitTimesInherit = !item.limitTimes.HasValue;
                item.limitFundInherit = !item.limitFund.HasValue;
                item.sameAsDefault = item.consumeMode == item.defaultMode;
            }

            return BsApi.Ok(new
            {
                total = items.Count,
                items,
                summary = BuildSummary(items),
                modeOptions = BsConsumeModeCatalog.Load(db).Select(m => (object)new
                {
                    value = m.value, label = m.label, hint = m.hint,
                }).ToArray(),
            });
        }

        /// <summary>GET api/consume/moc-modes/by-moc/{mocNo}：某终端的全部餐别配置。</summary>
        [HttpGet]
        [Route("by-moc/{mocNo}")]
        [BsRequire("consume:mode:view")]
        public IHttpActionResult ByMoc(string mocNo = null)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var terminal = db.QuerySingle<ConsumeTerminalBrief>(@"
    SELECT MOC_No AS mocNo, MOC_Name AS mocName, Area_No AS areaNo, ISNULL(Consume_Mode, 1) AS consumeMode,
           ISNULL(Key_Type, 0) AS keyType, ISNULL(Discount_Kind, 0) AS discountKind, IP_Addr AS ipAddr, Addr485 AS addr485
      FROM dbo.ST_MOC WHERE MOC_No = @no", SqlSession.P("@no", no));
            if (terminal == null) return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在，可能已被他人删除");

            var items = db.Query<ConsumeMocModeRow>(SelectSql + " WHERE m.Moc_No = @moc ORDER BY m.Repast_No",
                SqlSession.P("@moc", no));
            foreach (var item in items)
            {
                item.bgnTime = ConsumeRules.NormTime(item.bgnTime);
                item.endTime = ConsumeRules.NormTime(item.endTime);
                item.limitTimesInherit = !item.limitTimes.HasValue;
                item.limitFundInherit = !item.limitFund.HasValue;
                item.sameAsDefault = item.consumeMode == item.defaultMode;
            }

            var areaName = string.IsNullOrWhiteSpace(terminal.areaNo)
                ? string.Empty
                : db.Scalar("SELECT TOP 1 Area_Name FROM dbo.XF_Area WHERE Area_No = @no", SqlSession.P("@no", terminal.areaNo)) as string;

            return BsApi.Ok(new
            {
                terminal = new
                {
                    terminal.mocNo,
                    terminal.mocName,
                    terminal.areaNo,
                    areaName,
                    terminal.consumeMode,
                    terminal.keyType,
                    terminal.discountKind,
                    terminal.ipAddr,
                    terminal.addr485,
                },
                items,
                summary = BuildSummary(items),
                modeOptions = BsConsumeModeCatalog.Load(db).Select(m => (object)new
                {
                    value = m.value, label = m.label, hint = m.hint,
                }).ToArray(),
                keyValueHint = terminal.consumeMode == 2 ? "键值模式需在“键值设置”中为该终端配置键值组" : null,
                csHint = "折扣率保存在 BS_MocModeExt，CS 端界面不显示该字段，但会随终端下发",
            });
        }

        /// <summary>POST api/consume/moc-modes：新增终端餐别配置。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:mode:create")]
        public IHttpActionResult Create(ConsumeMocModeRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var mocNo = ConsumeRules.Trim(request.MocNo);
            if (mocNo.Length == 0) return BsApi.BadRequest("请选择终端");
            var repastNo = ConsumeRules.Trim(request.RepastNo);
            if (repastNo.Length == 0) return BsApi.BadRequest("请选择餐别");
            var mode = request.ConsumeMode;
            var error = ValidateExt(request);
            if (error != null) return error;

            var db = OpenDb();
            var terminal = db.QuerySingle<ConsumeTerminalBrief>(@"
    SELECT MOC_No AS mocNo, MOC_Name AS mocName, Area_No AS areaNo, System_No AS systemNo, Addr485 AS addr485,
           ISNULL(Consume_Mode, 1) AS consumeMode, ISNULL(KQ_UseType, 0) AS kqUseType
      FROM dbo.ST_MOC WHERE MOC_No = @no", SqlSession.P("@no", mocNo));
            if (terminal == null) return BsApi.BadRequest($"终端 {mocNo} 不存在");
            if (!string.Equals(terminal.systemNo, "SF", StringComparison.OrdinalIgnoreCase))
                return BsApi.BadRequest($"终端 {mocNo} 不属于消费子系统，不能配置餐别模式");
            if (!BsConsumeModeCatalog.AllowedModes(db, terminal.kqUseType).Contains(mode))
                return BsApi.BadRequest($"机型“{ConsumeMoc.Label(terminal.kqUseType)}”不支持消费模式 {mode}，或该模式不在 MODE_SF 中");

            var repastExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.SF_Repast WHERE Repast_No = @no AND ISNULL(BS_Is_Enable, 1) = 1",
                SqlSession.P("@no", repastNo)) > 0;
            if (!repastExists) return BsApi.BadRequest($"餐别 {repastNo} 不存在或已停用");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.SF_MocConsumeMode WHERE Moc_No = @moc AND Repast_No = @repast",
                    SqlSession.P("@moc", mocNo), SqlSession.P("@repast", repastNo));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"终端 {mocNo} 已存在餐别 {repastNo} 的配置，请直接修改或先删除");
                }

                db.Exec(@"INSERT INTO dbo.SF_MocConsumeMode (Moc_No, Repast_No, Consume_Mode, Remark)
    VALUES (@moc, @repast, @mode, @remark)",
                    SqlSession.P("@moc", mocNo),
                    SqlSession.P("@repast", repastNo),
                    SqlSession.P("@mode", (byte)mode),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 50)));

                var idKey = LastIdentity(db);
                SaveExt(db, idKey, request);

                ConsumeLog.Write(db, "SF_MocConsumeMode", mocNo + "/" + repastNo, "CREATE", null, null,
                    $"新增餐别模式：模式 {mode}、折扣率 {request.DiscountRate?.ToString(CultureInfo.InvariantCulture) ?? "不限"}",
                    CurrentUser, ClientIp);
                db.Commit();

                var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeMocMode, "SF_MocConsumeMode", mocNo + "/" + repastNo,
                    new[] { mocNo }, CurrentUser, "餐别消费模式变更");

                BsAudit.Log("consume-mode", "create", "mocmode", mocNo + "/" + repastNo, null, request);
                return BsApi.Ok(new { idKey, mocNo, repastNo, syncTaskNo = taskNo, warning = TerminalWarning(terminal) });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/moc-modes/{idKey}：修改配置。</summary>
        [HttpPut]
        [Route("{idKey}")]
        [BsRequire("consume:mode:update")]
        public IHttpActionResult Update(long idKey, ConsumeMocModeRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var mode = request.ConsumeMode;
            var error = ValidateExt(request);
            if (error != null) return error;

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeMocModeRow>(SelectSql + " WHERE m.ID_KEY = @id", SqlSession.P("@id", idKey));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "配置不存在，可能已被他人删除");
            if (!BsConsumeModeCatalog.AllowedModes(db, current.useType).Contains(mode))
                return BsApi.BadRequest($"机型“{ConsumeMoc.Label(current.useType)}”不支持消费模式 {mode}，或该模式不在 MODE_SF 中");

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.SF_MocConsumeMode SET Consume_Mode = @mode, Remark = @remark WHERE ID_KEY = @id",
                    SqlSession.P("@mode", (byte)mode),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 50)),
                    SqlSession.P("@id", idKey));
                SaveExt(db, idKey, request);

                if (current.consumeMode != mode)
                    ConsumeLog.Write(db, "SF_MocConsumeMode", (current.mocNo ?? string.Empty) + "/" + (current.repastNo ?? string.Empty),
                        "UPDATE", "Consume_Mode", current.consumeMode.ToString(CultureInfo.InvariantCulture),
                        mode.ToString(CultureInfo.InvariantCulture), CurrentUser, ClientIp);
                if (current.discountRate != request.DiscountRate)
                    ConsumeLog.Write(db, "BS_MocModeExt", idKey.ToString(CultureInfo.InvariantCulture), "UPDATE", "Discount_Rate",
                        current.discountRate?.ToString(CultureInfo.InvariantCulture), request.DiscountRate?.ToString(CultureInfo.InvariantCulture),
                        CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeMocMode, "SF_MocConsumeMode",
                (current.mocNo ?? string.Empty) + "/" + (current.repastNo ?? string.Empty),
                new[] { current.mocNo ?? string.Empty }, CurrentUser, "餐别消费模式变更");

            BsAudit.Log("consume-mode", "update", "mocmode", idKey.ToString(CultureInfo.InvariantCulture), current, request);
            return BsApi.Ok(new { idKey, syncTaskNo = taskNo });
        }

        /// <summary>DELETE api/consume/moc-modes/{idKey}：删除配置（主表与扩展表同事务）。</summary>
        [HttpDelete]
        [Route("{idKey}")]
        [BsRequire("consume:mode:delete")]
        public IHttpActionResult Delete(long idKey)
        {
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeMocModeRow>(SelectSql + " WHERE m.ID_KEY = @id", SqlSession.P("@id", idKey));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "配置不存在，可能已被他人删除");
                }

                db.Exec("DELETE FROM dbo.BS_MocModeExt WHERE ID_KEY = @id", SqlSession.P("@id", idKey));
                db.Exec("DELETE FROM dbo.SF_MocConsumeMode WHERE ID_KEY = @id", SqlSession.P("@id", idKey));
                ConsumeLog.Write(db, "SF_MocConsumeMode", (current.mocNo ?? string.Empty) + "/" + (current.repastNo ?? string.Empty),
                    "DELETE", null, "模式 " + current.consumeMode.ToString(CultureInfo.InvariantCulture), null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-mode", "delete", "mocmode", idKey.ToString(CultureInfo.InvariantCulture), null, null);
            return BsApi.Ok(new { idKey });
        }

        /// <summary>POST api/consume/moc-modes/copy：把源终端的配置批量复制到目标终端。</summary>
        [HttpPost]
        [Route("copy")]
        [BsRequire("consume:mode:update")]
        public IHttpActionResult Copy(ConsumeMocModeCopyRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var from = ConsumeRules.Trim(request.FromMocNo);
            if (from.Length == 0) return BsApi.BadRequest("请选择源终端");
            var targets = (request.ToMocNos ?? new List<string>())
                .Select(ConsumeRules.Trim).Where(no => no.Length > 0 && !string.Equals(no, from, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).ToList();
            if (targets.Count == 0) return BsApi.BadRequest("请选择目标终端（不能只有源终端自身）");

            var db = OpenDb();
            var source = db.Query<ConsumeMocModeRow>(SelectSql + " WHERE m.Moc_No = @moc ORDER BY m.Repast_No",
                SqlSession.P("@moc", from));
            if (source.Count == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "源终端没有餐别配置，无法复制");

            var copied = 0;
            var overwritten = 0;
            var failed = new List<object>();

            foreach (var target in targets)
            {
                db.Begin();
                try
                {
                    var useTypeValue = db.Scalar("SELECT TOP 1 ISNULL(KQ_UseType, 0) FROM dbo.ST_MOC WHERE MOC_No = @no AND System_No = 'SF'",
                        SqlSession.P("@no", target));
                    if (useTypeValue == null)
                    {
                        db.Rollback();
                        failed.Add(new { mocNo = target, message = "终端不存在或不属于消费子系统" });
                        continue;
                    }
                    var targetUseType = Convert.ToInt32(useTypeValue, CultureInfo.InvariantCulture);
                    var targetAllowed = BsConsumeModeCatalog.AllowedModes(db, targetUseType);
                    var unsupported = source.FirstOrDefault(row => !targetAllowed.Contains(row.consumeMode));
                    if (unsupported != null)
                    {
                        db.Rollback();
                        failed.Add(new { mocNo = target, message = $"机型“{ConsumeMoc.Label(targetUseType)}”不支持模式 {unsupported.consumeMode}，或该模式不在 MODE_SF 中" });
                        continue;
                    }

                    foreach (var row in source)
                    {
                        var existing = db.QuerySingle<ConsumeMocModeRow>(SelectSql + " WHERE m.Moc_No = @moc AND m.Repast_No = @repast",
                            SqlSession.P("@moc", target), SqlSession.P("@repast", row.repastNo));
                        if (existing != null)
                        {
                            if (!request.Overwrite) continue;
                            db.Exec("UPDATE dbo.SF_MocConsumeMode SET Consume_Mode = @mode, Remark = @remark WHERE ID_KEY = @id",
                                SqlSession.P("@mode", (byte)row.consumeMode),
                                SqlSession.P("@remark", row.remark),
                                SqlSession.P("@id", existing.idKey));
                            SaveExt(db, existing.idKey, new ConsumeMocModeRequest
                            {
                                DiscountRate = row.discountRate,
                                LimitTimes = row.limitTimes,
                                LimitFund = row.limitFund,
                            });
                            overwritten++;
                        }
                        else
                        {
                            db.Exec(@"INSERT INTO dbo.SF_MocConsumeMode (Moc_No, Repast_No, Consume_Mode, Remark)
    VALUES (@moc, @repast, @mode, @remark)",
                                SqlSession.P("@moc", target),
                                SqlSession.P("@repast", row.repastNo),
                                SqlSession.P("@mode", (byte)row.consumeMode),
                                SqlSession.P("@remark", row.remark));
                            var newKey = LastIdentity(db);
                            SaveExt(db, newKey, new ConsumeMocModeRequest
                            {
                                DiscountRate = row.discountRate,
                                LimitTimes = row.limitTimes,
                                LimitFund = row.limitFund,
                            });
                            copied++;
                        }
                    }

                    ConsumeLog.Write(db, "SF_MocConsumeMode", target, "CREATE", null, null,
                        $"从终端 {from} 复制 {source.Count} 条餐别配置（覆盖={request.Overwrite}）", CurrentUser, ClientIp);
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    failed.Add(new { mocNo = target, message = ex.Message });
                }
            }

            if (copied + overwritten > 0)
            {
                ConsumeSync.CreateTask(db, ConsumeSync.TypeMocMode, "SF_MocConsumeMode", "copy", targets,
                    CurrentUser, "批量复制餐别消费模式");
            }

            BsAudit.Log("consume-mode", "copy", "mocmode", from, null, new { copied, overwritten, failed = failed.Count });
            return BsApi.Ok(new { copied, overwritten, failed, targetCount = targets.Count });
        }

        /// <summary>POST api/consume/moc-modes/cleanup：清理与终端默认模式一致的冗余配置。</summary>
        [HttpPost]
        [Route("cleanup")]
        [BsRequire("consume:mode:update")]
        public IHttpActionResult Cleanup(ConsumeMocModeCleanupRequest request)
        {
            var mocNo = ConsumeRules.Trim(request?.MocNo);
            if (mocNo.Length == 0) return BsApi.BadRequest("请选择需要清理的终端");
            if (request != null && !request.Confirm) return BsApi.BadRequest("清理属于写操作，请确认后再执行");

            var db = OpenDb();
            var terminal = db.QuerySingle<ConsumeTerminalBrief>(
                "SELECT MOC_No AS mocNo, ISNULL(Consume_Mode, 1) AS consumeMode FROM dbo.ST_MOC WHERE MOC_No = @no",
                SqlSession.P("@no", mocNo));
            if (terminal == null) return BsApi.Fail((HttpStatusCode)404, "40404", "终端不存在");

            var redundant = db.Query<ConsumeMocModeRow>(SelectSql + " WHERE m.Moc_No = @moc AND m.Consume_Mode = @mode",
                SqlSession.P("@moc", mocNo), SqlSession.P("@mode", (byte)terminal.consumeMode));
            if (redundant.Count == 0) return BsApi.Ok(new { removed = 0, message = "没有与默认模式一致的冗余配置" });

            db.Begin();
            try
            {
                foreach (var row in redundant)
                {
                    db.Exec("DELETE FROM dbo.BS_MocModeExt WHERE ID_KEY = @id", SqlSession.P("@id", row.idKey));
                    db.Exec("DELETE FROM dbo.SF_MocConsumeMode WHERE ID_KEY = @id", SqlSession.P("@id", row.idKey));
                }
                ConsumeLog.Write(db, "SF_MocConsumeMode", mocNo, "DELETE", null,
                    string.Join(",", redundant.Select(row => row.repastNo)), null, CurrentUser, ClientIp,
                    $"清理与默认模式（{terminal.consumeMode}）一致的配置 {redundant.Count} 条");
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-mode", "cleanup", "mocmode", mocNo, null, new { removed = redundant.Count });
            return BsApi.Ok(new { removed = redundant.Count, repasts = redundant.Select(row => row.repastNo) });
        }

        /// <summary>自增主键取回：SCOPE_IDENTITY 与插入同事务同连接，比再查 MAX 安全。</summary>
        private static long LastIdentity(SqlSession db)
        {
            var value = db.Scalar("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");
            return value == null ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        private static void SaveExt(SqlSession db, long idKey, ConsumeMocModeRequest request)
        {
            db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.BS_MocModeExt WHERE ID_KEY = @id)
        UPDATE dbo.BS_MocModeExt SET Discount_Rate = @rate, Limit_Times = @times, Limit_Fund = @fund, Update_Time = GETDATE()
         WHERE ID_KEY = @id
    ELSE
        INSERT INTO dbo.BS_MocModeExt (ID_KEY, Discount_Rate, Limit_Times, Limit_Fund, Update_Time)
        VALUES (@id, @rate, @times, @fund, GETDATE())",
                SqlSession.P("@id", idKey),
                SqlSession.P("@rate", request.DiscountRate.HasValue ? (object)request.DiscountRate.Value : DBNull.Value),
                SqlSession.P("@times", request.LimitTimes.HasValue ? (object)request.LimitTimes.Value : DBNull.Value),
                SqlSession.P("@fund", request.LimitFund.HasValue ? (object)request.LimitFund.Value : DBNull.Value));
        }

        private static IHttpActionResult ValidateExt(ConsumeMocModeRequest request)
        {
            if (request.DiscountRate.HasValue && (request.DiscountRate.Value < 0 || request.DiscountRate.Value > 100))
                return BsApi.BadRequest("折扣率必须在 0 到 100 之间，留空表示不限");
            if (request.LimitTimes.HasValue && (request.LimitTimes.Value < 1 || request.LimitTimes.Value > 999))
                return BsApi.BadRequest("限次必须是 1 到 999 的整数，留空表示继承餐别值");
            if (request.LimitFund.HasValue && (request.LimitFund.Value < 0m || request.LimitFund.Value > 99999m))
                return BsApi.BadRequest("限额必须在 0 到 99999 之间，留空表示继承餐别值");
            return null;
        }

        private static string TerminalWarning(ConsumeTerminalBrief terminal)
        {
            if (!string.IsNullOrWhiteSpace(terminal.addr485)) return null;
            return "该终端为 IP 接入，若接入参数不完整，配置可能无法下发";
        }

        private static object BuildSummary(List<ConsumeMocModeRow> items)
        {
            var same = items.Count(item => item.consumeMode == item.defaultMode);
            return new
            {
                total = items.Count,
                sameAsDefault = same,
                message = items.Count == 0 ? "该终端暂无餐别覆盖，全部按默认模式消费" : $"本终端共 {items.Count} 条餐别覆盖，其中 {same} 条与默认模式相同（可清理）",
            };
        }

    }

    public class ConsumeMocModeRow
    {
        public long idKey { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string areaNo { get; set; }
        public string repastNo { get; set; }
        public string repastName { get; set; }
        public string bgnTime { get; set; }
        public string endTime { get; set; }
        public decimal repastPrice { get; set; }
        public int repastLimitTimes { get; set; }
        public decimal repastLimitFunds { get; set; }
        public byte defaultMode { get; set; }
        public int useType { get; set; }
        public byte consumeMode { get; set; }
        public string remark { get; set; }
        public int? discountRate { get; set; }
        public int? limitTimes { get; set; }
        public decimal? limitFund { get; set; }
        public DateTime? updateTime { get; set; }
        public bool limitTimesInherit { get; set; }
        public bool limitFundInherit { get; set; }
        public bool sameAsDefault { get; set; }
    }

    public class ConsumeTerminalBrief
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string areaNo { get; set; }
        public string systemNo { get; set; }
        public string ipAddr { get; set; }
        public string addr485 { get; set; }
        public byte consumeMode { get; set; }
        public int kqUseType { get; set; }
        public int keyType { get; set; }
        public int discountKind { get; set; }
    }

    public class ConsumeMocModeRequest
    {
        public string MocNo { get; set; }
        public string RepastNo { get; set; }
        public byte ConsumeMode { get; set; }
        public string Remark { get; set; }
        public int? DiscountRate { get; set; }
        public int? LimitTimes { get; set; }
        public decimal? LimitFund { get; set; }
    }

    public class ConsumeMocModeCopyRequest
    {
        public string FromMocNo { get; set; }
        public List<string> ToMocNos { get; set; }
        public bool Overwrite { get; set; }
    }

    public class ConsumeMocModeCleanupRequest
    {
        public string MocNo { get; set; }
        public bool Confirm { get; set; }
    }
}
