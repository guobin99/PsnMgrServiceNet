using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 补贴发放。CS 的发放依赖临时表与多段 SQL，BS 改为「批次 + 逐人明细」：
    /// 批次写 BS_SubsidyBatch / BS_SubsidyBatchItem，资金数据仍写 ST_Subsidy 与 ST_Card，
    /// 保证 CS 的补贴报表与发放记录可正常读取。
    /// 只使用补贴的帐户类别（Is_OnlySubsidy = 1）补贴余额被覆盖，其他帐户类别累加；
    /// 主账户一律累加，Subsidy_Flag 发放置 0、领取置 1。
    /// </summary>
    [RoutePrefix("api/card/subsidies")]
    public class BsSubsidiesController : ApiController
    {
        /// <summary>POST api/card/subsidies/preview：预览发放范围与金额（只读，不落库）。</summary>
        [HttpPost]
        [Route("preview")]
        [BsRequire("card:subsidy:issue")]
        public IHttpActionResult Preview([FromBody] FundSubsidyRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");

            var date = CardRules.ParseDate(request.SubsidyDate);
            if (date == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请选择补贴日期");

            decimal amount;
            var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
            if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);

            using (var db = SqlAccess.Open())
            {
                string scopeText;
                string scopeError;
                var scope = BuildScope(request.Scope, out scopeText, out scopeError);
                if (scopeError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", scopeError);

                var parameters = new List<SqlParameter>();
                var filter = BuildFilter(db, date.Value, scope, parameters);
                if (filter == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40024", "补贴日期不能早于上一批次日期");

                var personCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person p INNER JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID " +
                                               "LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID " +
                                               "LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No) " +
                                               "WHERE " + filter, parameters.ToArray());

                var items = db.Query<SubsidyPersonRow>(@"
SELECT TOP 50 p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_Name AS deptName, p.Card_No AS cardNo, RTRIM(c.Type_No) AS typeNo, ct.Type_Name AS typeName,
       CAST(ISNULL(ct.Is_OnlySubsidy, 0) AS INT) AS isOnlySubsidy,
       c.Card_State AS cardState, ISNULL(c.Card_Balance, 0) AS balance, ISNULL(c.Subsidy_Fund, 0) AS subsidyFund
  FROM dbo.ST_Person p
 INNER JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)
 WHERE " + filter + @"
 ORDER BY p.Person_No", parameters.ToArray());

                return BsApi.Ok(new
                {
                    subsidyDate = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    amount,
                    dataType = request.DataType,
                    scopeText,
                    personCount,
                    totalAmount = amount * personCount,
                    maxPersons = CardBiz.ConfigInt(db, "Card.Subsidy.MaxPersons", 500),
                    batchSize = CardBiz.ConfigInt(db, "Card.Subsidy.BatchSize", 500),
                    items,
                });
            }
        }

        /// <summary>POST api/card/subsidies/batches：创建批次（只写批次与名单，不写资金表）。</summary>
        [HttpPost]
        [Route("batches")]
        [BsRequire("card:subsidy:issue")]
        public IHttpActionResult CreateBatch([FromBody] FundSubsidyRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            var date = CardRules.ParseDate(request.SubsidyDate);
            if (date == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请选择补贴日期");

            decimal amount;
            var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
            if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);

            using (var db = SqlAccess.Open())
            {
                string scopeText;
                string scopeError;
                var scope = BuildScope(request.Scope, out scopeText, out scopeError);
                if (scopeError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", scopeError);

                var parameters = new List<SqlParameter>();
                var filter = BuildFilter(db, date.Value, scope, parameters);
                if (filter == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40024", "补贴日期不能早于上一批次日期");

                // 同一日期同类型批次未在执行时才能新建，避免重复发放
                var running = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.BS_SubsidyBatch
 WHERE CAST(Subsidy_Date AS DATE) = @date AND Data_Type = @type AND Status IN ('DRAFT', 'RUNNING')",
                    SqlSession.P("@date", date.Value.Date), SqlSession.P("@type", request.DataType));
                if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40927", "同一日期同类型已有待执行批次，请先执行或删除后再建");

                var personCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person p INNER JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID " +
                                               "LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID " +
                                               "LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No) " +
                                               "WHERE " + filter, parameters.ToArray());
                if (personCount == 0) return BsApi.Fail((HttpStatusCode)422, "42208", "发放范围未命中任何持卡人，请调整部门、帐户类别或人员范围");
                var maxPersons = CardBiz.ConfigInt(db, "Card.Subsidy.MaxPersons", 500);
                if (maxPersons > 0 && personCount > maxPersons)
                    return BsApi.Fail((HttpStatusCode)422, "42209", "命中人数 " + personCount + " 超过单批上限 " + maxPersons + " 人，请缩小范围或拆批");

                var batchNo = NextBatchNo(db, date.Value);
                var total = amount * personCount;

                db.Begin();
                try
                {
                    db.Exec(@"
INSERT INTO dbo.BS_SubsidyBatch
    (Batch_No, Subsidy_Date, Amount, Data_Type, Scope_Desc, Person_Count, Total_Amount,
     Success_Count, Fail_Count, Status, Remark, Create_User)
VALUES (@no, @date, @amount, @type, @scope, @count, @total, 0, 0, 'DRAFT', @remark, @user)",
                        SqlSession.P("@no", batchNo),
                        SqlSession.P("@date", date.Value.Date),
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@type", request.DataType),
                        SqlSession.P("@scope", CardBiz.Cut(scopeText, 200)),
                        SqlSession.P("@count", personCount),
                        SqlSession.P("@total", total),
                        SqlSession.P("@remark", CardBiz.Cut(request.Remark, 200)),
                        SqlSession.P("@user", CardBiz.Cut(userNo, 20) ?? string.Empty));

                    var itemParams = new List<SqlParameter>(parameters)
                    {
                        SqlSession.P("@no", batchNo),
                        SqlSession.P("@amount", amount),
                    };
                    db.Exec(@"
INSERT INTO dbo.BS_SubsidyBatchItem (Batch_No, Person_ID, Card_No, Amount, Status)
SELECT @no, p.Person_ID, p.Card_No, @amount, 'PENDING'
  FROM dbo.ST_Person p
 INNER JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)
 WHERE " + filter, itemParams.ToArray());

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("card-fund", "subsidy-batch-create", "BS_SubsidyBatch", batchNo,
                    null, new { amount, personCount, totalAmount = total, scope = scopeText, dataType = request.DataType });

                return BsApi.Ok(new { batchNo, personCount, totalAmount = total, status = "DRAFT", scopeText });
            }
        }

        /// <summary>POST api/card/subsidies/batches/{batchNo}/run：执行发放（逐人一个事务，失败项可重试）。</summary>
        [HttpPost]
        [Route("batches/{batchNo}/run")]
        [BsRequire("card:subsidy:issue")]
        public IHttpActionResult Run(string batchNo)
        {
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");
            if (string.IsNullOrWhiteSpace(batchNo)) return BsApi.BadRequest("请指定批次号");

            using (var db = SqlAccess.Open())
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");
                if (batch.status == "RUNNING") return BsApi.Fail(HttpStatusCode.Conflict, "40927", "批次正在执行，请稍后查看进度");
                if (batch.status == "DONE") return BsApi.Fail(HttpStatusCode.Conflict, "40927", "批次已全部完成，无需重复执行");
                if (batch.status == "REVERSED") return BsApi.Fail(HttpStatusCode.Conflict, "40928", "批次已冲正，不能再次执行");

                var claimed = db.Exec(@"
UPDATE dbo.BS_SubsidyBatch SET Status = 'RUNNING'
 WHERE Batch_No = @no AND Status IN ('DRAFT', 'PARTIAL', 'FAILED')", SqlSession.P("@no", batchNo));
                if (claimed != 1) return BsApi.Fail(HttpStatusCode.Conflict, "40927", "批次状态已变化，请刷新后重试");

                var pending = db.Query<SubsidyBatchItemRow>(@"
SELECT Batch_No AS batchNo, Person_ID AS personId, Amount AS amount, Status AS status
  FROM dbo.BS_SubsidyBatchItem
 WHERE Batch_No = @no AND Status IN ('PENDING', 'FAILED')
 ORDER BY Person_ID", SqlSession.P("@no", batchNo));

                var batchSize = CardBiz.ConfigInt(db, "Card.Subsidy.BatchSize", 500);
                if (batchSize <= 0) batchSize = 500;
                var success = 0;
                var failed = 0;
                var skipped = 0;

                for (var offset = 0; offset < pending.Count; offset += batchSize)
                {
                    var slice = pending.Skip(offset).Take(batchSize).ToList();
                    foreach (var item in slice)
                    {
                        var outcome = IssueOne(db, batch, item.personId, userNo);
                        if (outcome == "SUCCESS") success++;
                        else if (outcome == "SKIPPED") skipped++;
                        else failed++;
                    }
                }

                var successTotal = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SubsidyBatchItem WHERE Batch_No = @no AND Status = 'SUCCESS'",
                    SqlSession.P("@no", batchNo));
                var failTotal = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SubsidyBatchItem WHERE Batch_No = @no AND Status = 'FAILED'",
                    SqlSession.P("@no", batchNo));
                var status = failTotal == 0 ? "DONE" : (successTotal > 0 ? "PARTIAL" : "FAILED");

                db.Exec(@"
UPDATE dbo.BS_SubsidyBatch
   SET Success_Count = @success, Fail_Count = @fail, Status = @status, Finish_Time = GETDATE()
 WHERE Batch_No = @no",
                    SqlSession.P("@success", successTotal),
                    SqlSession.P("@fail", failTotal),
                    SqlSession.P("@status", status),
                    SqlSession.P("@no", batchNo));

                BsAudit.Log("card-fund", "subsidy-batch-run", "BS_SubsidyBatch", batchNo,
                    new { status = batch.status },
                    new { status, successTotal, failTotal, thisRunSuccess = success, thisRunFail = failed, skipped });

                return BsApi.Ok(new
                {
                    batchNo,
                    status,
                    personCount = batch.personCount,
                    successCount = successTotal,
                    failCount = failTotal,
                    thisRunSuccess = success,
                    thisRunFail = failed,
                    thisRunSkipped = skipped,
                });
            }
        }

        /// <summary>POST api/card/subsidies/batches/{batchNo}/reverse：按成功明细冲正，写反向流水不删原记录。</summary>
        [HttpPost]
        [Route("batches/{batchNo}/reverse")]
        [BsRequire("card:subsidy:issue")]
        public IHttpActionResult Reverse(string batchNo, [FromBody] FundReverseRequest request)
        {
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            using (var db = SqlAccess.Open())
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");
                if (batch.status != "DONE" && batch.status != "PARTIAL")
                    return BsApi.Fail(HttpStatusCode.Conflict, "40928", "只有已完成或部分成功的批次可以冲正");

                var claimed = db.Exec(@"
UPDATE dbo.BS_SubsidyBatch SET Status = 'RUNNING'
 WHERE Batch_No = @no AND Status IN ('DONE', 'PARTIAL')", SqlSession.P("@no", batchNo));
                if (claimed != 1) return BsApi.Fail(HttpStatusCode.Conflict, "40927", "批次状态已变化，请刷新后重试");

                var items = db.Query<SubsidyBatchItemRow>(@"
SELECT Batch_No AS batchNo, Person_ID AS personId, Amount AS amount
  FROM dbo.BS_SubsidyBatchItem WHERE Batch_No = @no AND Status = 'SUCCESS' ORDER BY Person_ID",
                    SqlSession.P("@no", batchNo));

                var reversed = 0;
                var failed = 0;
                foreach (var item in items)
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance = ISNULL(Card_Balance, 0) - @amount,
       Subsidy_Fund = CASE WHEN ISNULL(Subsidy_Fund, 0) - @amount < 0 THEN 0 ELSE ISNULL(Subsidy_Fund, 0) - @amount END,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId AND ISNULL(Card_Balance, 0) >= @amount",
                            SqlSession.P("@amount", item.amount),
                            SqlSession.P("@personId", item.personId));
                        if (affected != 1)
                        {
                            db.Rollback();
                            db.Exec("UPDATE dbo.BS_SubsidyBatchItem SET Status = 'FAILED', Error_Message = @msg, Op_Time = GETDATE() WHERE Batch_No = @no AND Person_ID = @id",
                                SqlSession.P("@msg", CardBiz.Cut("冲正时主账户余额不足", 200)),
                                SqlSession.P("@no", batchNo),
                                SqlSession.P("@id", item.personId));
                            failed++;
                            continue;
                        }

                        db.Exec(@"
INSERT INTO dbo.ST_Subsidy (Person_ID, Subsidy_Date, Subsidy_Fund, Plan_Fund, User_No, Remark, Data_Type, Create_Time)
VALUES (@personId, GETDATE(), @neg, @neg, @userNo, @remark, @type, GETDATE())",
                            SqlSession.P("@personId", item.personId),
                            SqlSession.P("@neg", -item.amount),
                            SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                            SqlSession.P("@remark", CardBiz.Cut("冲正 " + batchNo, 50)),
                            SqlSession.P("@type", batch.dataType));

                        FundBiz.WriteLog(db, new FundLogEntry
                        {
                            PersonId = item.personId,
                            OpType = FundOpType.SubsidyIssue,
                            Amount = -item.amount,
                            BeforeBalance = null,
                            AfterBalance = null,
                            VoucherNo = null,
                            RequestNo = null,
                            Source = FundBiz.SourceBatch,
                            OpUser = userNo,
                            ClientIp = ClientIp(),
                            Remark = CardBiz.Cut("冲正批次 " + batchNo + (request == null || string.IsNullOrWhiteSpace(request.Reason) ? string.Empty : "：" + request.Reason), 200),
                            Ext1 = batchNo,
                            Ext2 = "REVERSE",
                        });

                        db.Exec("UPDATE dbo.BS_SubsidyBatchItem SET Status = 'SKIPPED', Error_Message = @msg, Op_Time = GETDATE() WHERE Batch_No = @no AND Person_ID = @id",
                            SqlSession.P("@msg", CardBiz.Cut("已冲正", 200)),
                            SqlSession.P("@no", batchNo),
                            SqlSession.P("@id", item.personId));

                        db.Commit();
                        reversed++;
                    }
                    catch
                    {
                        db.Rollback();
                        failed++;
                    }
                }

                db.Exec(@"
UPDATE dbo.BS_SubsidyBatch SET Status = 'REVERSED', Finish_Time = GETDATE(),
       Success_Count = 0, Fail_Count = @fail
 WHERE Batch_No = @no",
                    SqlSession.P("@fail", failed),
                    SqlSession.P("@no", batchNo));

                BsAudit.Log("card-fund", "subsidy-batch-reverse", "BS_SubsidyBatch", batchNo,
                    new { batch.status }, new { reversed, failed, reason = request == null ? null : request.Reason });

                return BsApi.Ok(new { batchNo, status = "REVERSED", reversed, failed });
            }
        }

        /// <summary>GET api/card/subsidies/batches：批次列表。</summary>
        [HttpGet]
        [Route("batches")]
        [BsRequire("card:subsidy:view")]
        public IHttpActionResult Batches(
            string status = null,
            string dateFrom = null,
            string dateTo = null,
            int page = 1,
            int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string> { "1 = 1" };
                if (!string.IsNullOrWhiteSpace(status))
                {
                    where.Add("Status = @status");
                    parameters.Add(SqlSession.P("@status", status.Trim().ToUpperInvariant()));
                }
                var from = CardRules.ParseDate(dateFrom);
                if (from != null)
                {
                    where.Add("Subsidy_Date >= @from");
                    parameters.Add(SqlSession.P("@from", from.Value));
                }
                var to = CardRules.ParseDate(dateTo);
                if (to != null)
                {
                    where.Add("Subsidy_Date < DATEADD(day, 1, @to)");
                    parameters.Add(SqlSession.P("@to", to.Value));
                }

                var filter = string.Join(" AND ", where);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SubsidyBatch WHERE " + filter, parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));
                // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
                var items = db.Query<SubsidyBatchRow>(@"
SELECT * FROM (
SELECT Batch_No AS batchNo, Subsidy_Date AS subsidyDate, Amount AS amount, Data_Type AS dataType,
       Scope_Desc AS scopeDesc, Person_Count AS personCount, Total_Amount AS totalAmount,
       Success_Count AS successCount, Fail_Count AS failCount, Status AS status, Remark AS remark,
       Create_User AS createUser, Create_Time AS createTime, Finish_Time AS finishTime,
       ROW_NUMBER() OVER (ORDER BY Subsidy_Date DESC, Batch_No DESC) AS __rn
  FROM dbo.BS_SubsidyBatch
 WHERE " + filter + @"
) t WHERE t.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/subsidies/batches/{batchNo}：批次详情与逐人结果。</summary>
        [HttpGet]
        [Route("batches/{batchNo}")]
        [BsRequire("card:subsidy:view")]
        public IHttpActionResult BatchDetail(string batchNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");

                var items = db.Query<SubsidyBatchItemRow>(@"
SELECT i.Batch_No AS batchNo, i.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       i.Card_No AS cardNo, i.Amount AS amount, i.Status AS status, i.Error_Message AS errorMessage, i.Op_Time AS opTime
  FROM dbo.BS_SubsidyBatchItem i
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = i.Person_ID
 WHERE i.Batch_No = @no
 ORDER BY CASE i.Status WHEN 'FAILED' THEN 0 WHEN 'PENDING' THEN 1 ELSE 2 END, i.Person_ID", SqlSession.P("@no", batchNo));

                return BsApi.Ok(new { batch, items });
            }
        }

        /// <summary>POST api/card/subsidies/collect：领取登记，写 XF_Subsidy 并增加卡补贴余额。</summary>
        [HttpPost]
        [Route("collect")]
        [BsRequire("card:subsidy:collect")]
        public IHttpActionResult Collect([FromBody] FundSubsidyCollectRequest request)
        {
            if (request == null || request.PersonId <= 0) return BsApi.BadRequest("请选择人员");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            using (var db = SqlAccess.Open())
            {
                var previous = FundBiz.FindByRequest(db, request.RequestNo);
                if (previous != null && previous.opType == FundOpType.SubsidyCollect && previous.personId == request.PersonId)
                {
                    return BsApi.Ok(new
                    {
                        idKey = 0,
                        logId = previous.idKey,
                        amount = previous.amount,
                        subsidyAfter = previous.afterSubsidy,
                        duplicate = true,
                    }, "重复提交，返回首次领取结果");
                }

                var context = FundBiz.Context(db, request.PersonId);
                if (context == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或尚未开户");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能领取补贴");
                if (context.cardState != CardState.Normal)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态为" + CardState.Text(context.cardState) + "，不能领取补贴");

                var amount = 0m;
                var subsidyBefore = context.subsidyFund ?? 0m;
                if (string.IsNullOrWhiteSpace(request.Amount))
                {
                    amount = subsidyBefore;
                    if (amount <= 0m) return BsApi.Fail(HttpStatusCode.Conflict, "40921", "该人员当前没有可领取的补贴余额");
                }
                else
                {
                    var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
                    if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);
                    if (amount > subsidyBefore)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40921",
                            "领取金额不能超过补贴余额 " + subsidyBefore.ToString("0.00", CultureInfo.InvariantCulture) + " 元");
                }

                var voucher = FundBiz.VoucherNo(db, "SB");
                long recordId;
                long logId;
                db.Begin();
                try
                {
                    // 领取发生在窗口而非机台：Card_No 固定 0、Moc_No 固定 000000、Card_Balance 固定 0，与 CS 一致
                    var inserted = db.Scalar(@"
INSERT INTO dbo.XF_Subsidy (Person_ID, Card_No, Apply_Time, Subsidy_Fund, Card_Balance, Apply_State, Moc_No)
OUTPUT INSERTED.ID_Key
VALUES (@personId, '0', GETDATE(), @amount, 0, 3, '000000')",
                        SqlSession.P("@personId", request.PersonId),
                        SqlSession.P("@amount", amount));
                    recordId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                    var affected = db.Exec(@"
UPDATE dbo.ST_Card
   SET Subsidy_Fund = ISNULL(Subsidy_Fund, 0) + @amount,
       Subsidy_Flag = 1,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId AND Card_State = 0",
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@personId", request.PersonId));
                    if (affected != 1)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态已变化，领取未执行");
                    }

                    logId = FundBiz.WriteLog(db, new FundLogEntry
                    {
                        PersonId = request.PersonId,
                        CardNo = context.cardNo,
                        OpType = FundOpType.SubsidyCollect,
                        Amount = amount,
                        BeforeBalance = context.balance,
                        AfterBalance = context.balance,
                        BeforeSmall = context.smallBalance,
                        AfterSmall = context.smallBalance,
                        BeforeSubsidy = subsidyBefore,
                        AfterSubsidy = subsidyBefore + amount,
                        VoucherNo = voucher,
                        RequestNo = request.RequestNo,
                        Source = FundBiz.SourceWeb,
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = CardBiz.Cut(request.Remark ?? "补贴领取", 200),
                        Ext1 = recordId.ToString(CultureInfo.InvariantCulture),
                    });

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("card-fund", "subsidy-collect", "XF_Subsidy",
                    recordId.ToString(CultureInfo.InvariantCulture),
                    new { subsidyBefore }, new { amount, subsidyAfter = subsidyBefore + amount });

                return BsApi.Ok(new
                {
                    idKey = recordId,
                    logId,
                    voucherNo = voucher,
                    cardNo = context.cardNo,
                    amount,
                    subsidyBefore,
                    subsidyAfter = subsidyBefore + amount,
                    opUser = userNo,
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>POST api/card/subsidies/collect/{id}/revoke：领取撤销（写负记录，不删原记录）。</summary>
        [HttpPost]
        [Route("collect/{id:int}/revoke")]
        [BsRequire("card:subsidy:collect")]
        public IHttpActionResult Revoke(int id, [FromBody] FundReverseRequest request)
        {
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            using (var db = SqlAccess.Open())
            {
                var record = db.QuerySingle<FundRecordRow>(@"
SELECT ID_Key AS idKey, Person_ID AS personId, Subsidy_Fund AS amount, Apply_State AS dataType,
       Apply_Time AS opTime, Card_No AS cardNo
  FROM dbo.XF_Subsidy WHERE ID_Key = @id", SqlSession.P("@id", id));
                if (record == null) return BsApi.NotFound("领取记录不存在");
                var state = db.ScalarInt("SELECT ISNULL(Apply_State, 0) FROM dbo.XF_Subsidy WHERE ID_Key = @id", SqlSession.P("@id", id));
                if (state != 3) return BsApi.Fail(HttpStatusCode.Conflict, "40928", "该记录状态不允许撤销");
                var amount = record.amount ?? 0m;
                if (amount <= 0m) return BsApi.Fail(HttpStatusCode.Conflict, "40928", "负记录不能再次撤销");

                // XF_Subsidy 没有备注列，撤销与原记录的关联记在 BS_FundLog（Ext1 = REVOKE:原ID）
                var already = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_FundLog WHERE Op_Type = 'SUBSIDY_REVOKE' AND Ext1 = @ext",
                    SqlSession.P("@ext", "REVOKE:" + id.ToString(CultureInfo.InvariantCulture)));
                if (already > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40927", "该领取记录已撤销，不能重复撤销");

                var context = FundBiz.Context(db, record.personId);
                var subsidyBefore = context == null ? 0m : (context.subsidyFund ?? 0m);
                var voucher = FundBiz.VoucherNo(db, "SB");
                long newId;
                long logId;
                db.Begin();
                try
                {
                    var inserted = db.Scalar(@"
INSERT INTO dbo.XF_Subsidy (Person_ID, Card_No, Apply_Time, Subsidy_Fund, Card_Balance, Apply_State, Moc_No)
OUTPUT INSERTED.ID_Key
VALUES (@personId, '0', GETDATE(), @amount, 0, 3, '000000')",
                        SqlSession.P("@personId", record.personId),
                        SqlSession.P("@amount", -amount));
                    newId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                    db.Exec(@"
UPDATE dbo.ST_Card
   SET Subsidy_Fund = CASE WHEN ISNULL(Subsidy_Fund, 0) - @amount < 0 THEN 0 ELSE ISNULL(Subsidy_Fund, 0) - @amount END,
       Subsidy_Flag = CASE WHEN ISNULL(Subsidy_Fund, 0) - @amount <= 0 THEN 0 ELSE 1 END,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId",
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@personId", record.personId));

                    logId = FundBiz.WriteLog(db, new FundLogEntry
                    {
                        PersonId = record.personId,
                        CardNo = record.cardNo,
                        OpType = FundOpType.SubsidyRevoke,
                        Amount = -amount,
                        BeforeBalance = context == null ? (decimal?)null : context.balance,
                        AfterBalance = context == null ? (decimal?)null : context.balance,
                        BeforeSubsidy = subsidyBefore,
                        AfterSubsidy = Math.Max(0m, subsidyBefore - amount),
                        VoucherNo = voucher,
                        RequestNo = request == null ? null : request.RequestNo,
                        Source = FundBiz.SourceWeb,
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = CardBiz.Cut("撤销领取 " + id + (request == null || string.IsNullOrWhiteSpace(request.Reason) ? string.Empty : "：" + request.Reason), 200),
                        Ext1 = "REVOKE:" + id.ToString(CultureInfo.InvariantCulture),
                        Ext2 = newId.ToString(CultureInfo.InvariantCulture),
                    });

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                return BsApi.Ok(new
                {
                    idKey = newId,
                    logId,
                    sourceId = id,
                    amount = -amount,
                    subsidyAfter = Math.Max(0m, subsidyBefore - amount),
                });
            }
        }

        /// <summary>POST api/card/subsidies/clear：补贴清理，调用 CS 存储过程 SF_PD_ClearSubsidy。</summary>
        [HttpPost]
        [Route("clear")]
        [BsRequire("card:subsidy:clear")]
        public IHttpActionResult Clear([FromBody] FundSubsidyClearRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            var subsidyBegin = CardRules.ParseDate(request.SubsidyBegin);
            var subsidyEnd = CardRules.ParseDate(request.SubsidyEnd);
            var consumeBegin = CardRules.ParseDate(request.ConsumeBegin);
            var consumeEnd = CardRules.ParseDate(request.ConsumeEnd);
            if (subsidyBegin == null || subsidyEnd == null || consumeBegin == null || consumeEnd == null)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "补贴区间与消费区间的开始、结束日期都必须填写");
            if (subsidyEnd.Value < subsidyBegin.Value)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "补贴结束日期不能早于开始日期");
            if (consumeEnd.Value < consumeBegin.Value)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "消费结束日期不能早于开始日期");

            using (var db = SqlAccess.Open())
            {
                var confirm = CardBiz.Config(db, "Card.Subsidy.ClearConfirm", "确认清理");
                if (!string.Equals((request.ConfirmText ?? string.Empty).Trim(), confirm, StringComparison.Ordinal))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请输入确认短语「" + confirm + "」后再执行清理");

                var hasProc = db.ScalarInt("SELECT COUNT(1) FROM sys.objects WHERE object_id = OBJECT_ID('dbo.SF_PD_ClearSubsidy') AND type = 'P'");
                if (hasProc == 0) return BsApi.Fail(HttpStatusCode.InternalServerError, "50001", "数据库缺少存储过程 SF_PD_ClearSubsidy，请先执行 CS 升级脚本");

                try
                {
                    db.Exec("EXEC dbo.SF_PD_ClearSubsidy @SubsidyBegin = @b1, @SubsidyEnd = @e1, @ConsumeBegin = @b2, @ConsumeEnd = @e2, @UserNo = @user",
                        SqlSession.P("@b1", subsidyBegin.Value.Date),
                        SqlSession.P("@e1", subsidyEnd.Value.Date.AddDays(1).AddSeconds(-1)),
                        SqlSession.P("@b2", consumeBegin.Value.Date),
                        SqlSession.P("@e2", consumeEnd.Value.Date.AddDays(1).AddSeconds(-1)),
                        SqlSession.P("@user", CardBiz.Cut(userNo, 20) ?? string.Empty));
                }
                catch (Exception ex)
                {
                    BsAudit.Log("card-fund", "subsidy-clear", "ST_Subsidy", null, null, request, false, ex.Message);
                    return BsApi.Fail(HttpStatusCode.InternalServerError, "50001", "补贴清理执行失败：" + ex.Message);
                }

                var remark = "补贴 " + subsidyBegin.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "~"
                             + subsidyEnd.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                             + "，消费 " + consumeBegin.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "~"
                             + consumeEnd.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                FundBiz.WriteLog(db, new FundLogEntry
                {
                    PersonId = 0,
                    OpType = FundOpType.SubsidyClear,
                    Amount = null,
                    Source = FundBiz.SourceWeb,
                    OpUser = userNo,
                    ClientIp = ClientIp(),
                    VoucherNo = FundBiz.VoucherNo(db, "SB"),
                    RequestNo = request.RequestNo,
                    Remark = CardBiz.Cut(remark, 200),
                    Ext1 = CardBiz.Cut(request.RequestNo, 40),
                });

                BsAudit.Log("card-fund", "subsidy-clear", "ST_Subsidy", null,
                    null, new { request.SubsidyBegin, request.SubsidyEnd, request.ConsumeBegin, request.ConsumeEnd });

                return BsApi.Ok(new
                {
                    executed = true,
                    subsidyBegin = subsidyBegin.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    subsidyEnd = subsidyEnd.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    consumeBegin = consumeBegin.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    consumeEnd = consumeEnd.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    opUser = userNo,
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>读取批次汇总。</summary>
        private static SubsidyBatchRow LoadBatch(SqlSession db, string batchNo)
        {
            return db.QuerySingle<SubsidyBatchRow>(@"
SELECT Batch_No AS batchNo, Subsidy_Date AS subsidyDate, Amount AS amount, Data_Type AS dataType,
       Scope_Desc AS scopeDesc, Person_Count AS personCount, Total_Amount AS totalAmount,
       Success_Count AS successCount, Fail_Count AS failCount, Status AS status, Remark AS remark,
       Create_User AS createUser, Create_Time AS createTime, Finish_Time AS finishTime
  FROM dbo.BS_SubsidyBatch WHERE Batch_No = @no", SqlSession.P("@no", batchNo));
        }

        /// <summary>单个人发放：回填上一期使用额 → 写 ST_Subsidy → 更新卡余额 → 写审计。</summary>
        private string IssueOne(SqlSession db, SubsidyBatchRow batch, int personId, string userNo)
        {
            var person = db.QuerySingle<SubsidyPersonRow>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName, p.Card_No AS cardNo,
       c.Card_State AS cardState, ISNULL(c.Card_Balance, 0) AS balance, ISNULL(c.Subsidy_Fund, 0) AS subsidyFund,
       CAST(ISNULL(ct.Is_OnlySubsidy, 0) AS INT) AS isOnlySubsidy
  FROM dbo.ST_Person p
 INNER JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)
 WHERE p.Person_ID = @id", SqlSession.P("@id", personId));

            if (person == null)
            {
                MarkItem(db, batch.batchNo, personId, "FAILED", "人员或卡记录已不存在");
                return "FAILED";
            }
            if (person.cardState != CardState.Normal)
            {
                MarkItem(db, batch.batchNo, personId, "FAILED", "卡状态为" + CardState.Text(person.cardState) + "，不发放");
                return "FAILED";
            }

            var exists = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_Subsidy
 WHERE Person_ID = @id AND CAST(Subsidy_Date AS DATE) = @date",
                SqlSession.P("@id", personId), SqlSession.P("@date", batch.subsidyDate.Date));
            if (exists > 0)
            {
                MarkItem(db, batch.batchNo, personId, "SKIPPED", "该人员补贴日期已有发放记录，跳过");
                return "SKIPPED";
            }

            var amount = batch.amount;
            var balanceBefore = person.balance ?? 0m;
            var subsidyBefore = person.subsidyFund ?? 0m;
            var subsidyAfter = person.isOnlySubsidy == 1 ? amount : subsidyBefore + amount;

            db.Begin();
            try
            {
                // 1 回填上一期实际使用额（用 ST_SubsidyAccount.Consume_Fund 推算，口径与 CS 临时表一致）
                if (CardBiz.ConfigInt(db, "Card.Subsidy.Backfill", 1) == 1)
                {
                    db.Exec(@"
UPDATE s
   SET s.Subsidy_Fund = CASE WHEN ISNULL(a.Consume_Fund, 0) < ISNULL(s.Plan_Fund, 0)
                             THEN ISNULL(a.Consume_Fund, 0) ELSE ISNULL(s.Plan_Fund, 0) END
  FROM dbo.ST_Subsidy s
  LEFT JOIN dbo.ST_SubsidyAccount a ON a.Person_ID = s.Person_ID
 WHERE s.ID_KEY = (SELECT MAX(ID_KEY) FROM dbo.ST_Subsidy WHERE Person_ID = @id AND Data_Type = 0)
   AND s.Data_Type = 0
   AND s.Subsidy_Date < @date
   AND ISNULL(s.Plan_Fund, 0) > ISNULL(a.Consume_Fund, 0)",
                        SqlSession.P("@id", personId), SqlSession.P("@date", batch.subsidyDate.Date));
                }

                // 2 写发放记录，计划与实发同值
                var flowId = db.Scalar(@"
INSERT INTO dbo.ST_Subsidy (Person_ID, Subsidy_Date, Subsidy_Fund, Plan_Fund, User_No, Remark, Data_Type, Create_Time)
OUTPUT INSERTED.ID_KEY
VALUES (@personId, @date, @amount, @amount, @userNo, @remark, @type, GETDATE())",
                    SqlSession.P("@personId", personId),
                    SqlSession.P("@date", batch.subsidyDate.Date),
                    SqlSession.P("@amount", amount),
                    SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                    SqlSession.P("@remark", CardBiz.Cut(batch.remark, 50)),
                    SqlSession.P("@type", batch.dataType));

                // 3 只使用补贴的帐户类别覆盖补贴余额，其他帐户类别累加；主账户一律累加；补贴标记置 0
                var affected = db.Exec(@"
UPDATE c
   SET c.Subsidy_Flag = 0,
       c.Subsidy_Fund = CASE WHEN ISNULL(t.Is_OnlySubsidy, 0) = 1
                             THEN @amount ELSE ISNULL(c.Subsidy_Fund, 0) + @amount END,
       c.Card_Balance = ISNULL(c.Card_Balance, 0) + @amount,
       c.Update_Time = GETDATE()
  FROM dbo.ST_Card c
  LEFT JOIN dbo.ST_CardType t ON RTRIM(t.Type_No) = RTRIM(c.Type_No)
 WHERE c.Person_ID = @personId AND c.Card_State = 0",
                    SqlSession.P("@amount", amount), SqlSession.P("@personId", personId));
                if (affected != 1)
                {
                    db.Rollback();
                    MarkItem(db, batch.batchNo, personId, "FAILED", "卡状态已变化，未发放");
                    return "FAILED";
                }

                FundBiz.WriteLog(db, new FundLogEntry
                {
                    PersonId = personId,
                    CardNo = person.cardNo,
                    OpType = FundOpType.SubsidyIssue,
                    Amount = amount,
                    BeforeBalance = balanceBefore,
                    AfterBalance = balanceBefore + amount,
                    BeforeSmall = null,
                    AfterSmall = null,
                    BeforeSubsidy = subsidyBefore,
                    AfterSubsidy = subsidyAfter,
                    VoucherNo = null,
                    RequestNo = null,
                    Source = FundBiz.SourceBatch,
                    OpUser = userNo,
                    ClientIp = ClientIp(),
                    Remark = CardBiz.Cut("批次 " + batch.batchNo, 200),
                    Ext1 = batch.batchNo,
                    Ext2 = flowId == null ? null : flowId.ToString(),
                });

                db.Commit();
            }
            catch (Exception ex)
            {
                db.Rollback();
                MarkItem(db, batch.batchNo, personId, "FAILED", ex.Message);
                return "FAILED";
            }

            MarkItem(db, batch.batchNo, personId, "SUCCESS", null);
            return "SUCCESS";
        }

        private static void MarkItem(SqlSession db, string batchNo, int personId, string status, string message)
        {
            db.Exec(@"
UPDATE dbo.BS_SubsidyBatchItem
   SET Status = @status, Error_Message = @msg, Op_Time = GETDATE()
 WHERE Batch_No = @no AND Person_ID = @id",
                SqlSession.P("@status", status),
                SqlSession.P("@msg", CardBiz.Cut(message, 200)),
                SqlSession.P("@no", batchNo),
                SqlSession.P("@id", personId));
        }

        /// <summary>批次号：SB + 补贴日期 + 两位当日序号。</summary>
        private static string NextBatchNo(SqlSession db, DateTime date)
        {
            var head = "SB" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var used = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SubsidyBatch WHERE Batch_No LIKE @like",
                SqlSession.P("@like", head + "%"));
            for (var i = used + 1; i <= used + 100; i++)
            {
                var candidate = head + i.ToString("00", CultureInfo.InvariantCulture);
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SubsidyBatch WHERE Batch_No = @no",
                        SqlSession.P("@no", candidate)) == 0) return candidate;
            }
            return head + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        }

        /// <summary>解析发放范围：至少选择部门、帐户类别或人员之一。</summary>
        private static FundSubsidyScope BuildScope(FundSubsidyScope scope, out string text, out string error)
        {
            error = null;
            var built = scope ?? new FundSubsidyScope();
            var parts = new List<string>();
            if (built.DeptIds != null && built.DeptIds.Count > 0) parts.Add("部门 " + built.DeptIds.Count + " 个");
            if (built.TypeNos != null && built.TypeNos.Count > 0) parts.Add("帐户类别 " + string.Join("/", built.TypeNos));
            if (built.PersonIds != null && built.PersonIds.Count > 0) parts.Add("指定人员 " + built.PersonIds.Count + " 人");
            if (parts.Count == 0) error = "请至少选择部门、帐户类别或人员之一作为发放范围";
            text = string.Join("；", parts);
            return built;
        }

        /// <summary>组装取数条件；返回 null 表示补贴日期早于上一批次。</summary>
        private static string BuildFilter(SqlSession db, DateTime date, FundSubsidyScope scope, List<SqlParameter> parameters)
        {
            var lastDate = db.Scalar("SELECT MAX(Subsidy_Date) FROM dbo.BS_SubsidyBatch WHERE Status IN ('DONE', 'PARTIAL')");
            if (lastDate is DateTime && date.Date < ((DateTime)lastDate).Date) return null;

            parameters.Add(SqlSession.P("@date", date.Date));
            var where = new List<string>
            {
                "ISNULL(p.Is_Del, 0) = 0",
                "c.Card_State = 0",
                "NOT EXISTS (SELECT 1 FROM dbo.ST_Subsidy s WHERE s.Person_ID = p.Person_ID AND CAST(s.Subsidy_Date AS DATE) = @date)",
            };

            var scopes = new List<string>();
            if (scope.DeptIds != null && scope.DeptIds.Count > 0)
            {
                var inClause = FundBiz.IntIn(scope.DeptIds, "dept", parameters);
                scopes.Add("(p.Dept_ID IN (" + inClause + ") OR d.Dept_No LIKE @deptPrefix)");
                var deptNo = db.Scalar("SELECT TOP 1 Dept_No FROM dbo.ST_Department WHERE Dept_ID = @id",
                    SqlSession.P("@id", scope.DeptIds[0])) as string ?? string.Empty;
                parameters.Add(SqlSession.P("@deptPrefix", deptNo + "%"));
            }
            if (scope.TypeNos != null && scope.TypeNos.Count > 0)
                scopes.Add("RTRIM(c.Type_No) IN (" + FundBiz.TextIn(scope.TypeNos, "type", parameters) + ")");
            if (scope.PersonIds != null && scope.PersonIds.Count > 0)
                scopes.Add("p.Person_ID IN (" + FundBiz.IntIn(scope.PersonIds, "person", parameters) + ")");

            where.Add("(" + string.Join(" OR ", scopes) + ")");
            return string.Join(" AND ", where);
        }

        private static string ClientIp()
        {
            var context = HttpContext.Current;
            if (context == null || context.Request == null) return string.Empty;
            return context.Request.UserHostAddress ?? string.Empty;
        }
    }

    /// <summary>发放范围。</summary>
    public class FundSubsidyScope
    {
        public List<int> DeptIds { get; set; }
        public List<string> TypeNos { get; set; }
        public List<int> PersonIds { get; set; }
    }

    /// <summary>补贴发放请求体（预览与建批次共用）。</summary>
    public class FundSubsidyRequest
    {
        public string SubsidyDate { get; set; }
        public string Amount { get; set; }
        public int DataType { get; set; }
        public FundSubsidyScope Scope { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
    }

    /// <summary>补贴领取请求体。</summary>
    public class FundSubsidyCollectRequest
    {
        public int PersonId { get; set; }
        public string Amount { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
    }

    /// <summary>补贴清理请求体，四个日期必须成对。</summary>
    public class FundSubsidyClearRequest
    {
        public string SubsidyBegin { get; set; }
        public string SubsidyEnd { get; set; }
        public string ConsumeBegin { get; set; }
        public string ConsumeEnd { get; set; }
        public string ConfirmText { get; set; }
        public string RequestNo { get; set; }
    }

    /// <summary>冲正/撤销请求体。</summary>
    public class FundReverseRequest
    {
        public string Reason { get; set; }
        public string RequestNo { get; set; }
    }
}
