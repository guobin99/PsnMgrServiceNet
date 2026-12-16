using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Consume
    {


    /// <summary>
    /// U 盘导入消费（文档第七章，菜单 900224）。
    /// 字段顺序、模式位、时间格式全部按 CS 的 uImportConsume.pas 原文实现（7.7 兼容要求）：
    /// 机号(Addr485) 模式 操作员卡号 卡号 卡余额 时间(19位) 金额 [模式相关附加段]。
    /// 与 CS 的差异只有三处：解析与入库分两步、入库整批事务、失败整批回滚（CS 的 RollbackTrans 被注释掉）。
    /// </summary>
    [RoutePrefix("api/consume/import")]
    public class ConsumeImportController : BsConsumeControllerBase
    {
        private const string Purpose = "import";
        private const int MaxFileBytes = 20 * 1024 * 1024;

        /// <summary>CS 用 pos(' ') 逐段取，时间占 19 个字符且内含空格，这里用一条正则把前 7 段固定下来。</summary>
        private static readonly Regex LineRegex = new Regex(
            @"^\s*(?<moc>\S+)\s+(?<mode>\S+)\s+(?<opt>\S+)\s+(?<card>\S+)\s+(?<balance>\S+)\s+(?<time>\d{4}-\d{1,2}-\d{1,2}\s+\d{1,2}:\d{2}:\d{2})\s+(?<fund>\S+)(?:\s+(?<rest>.*))?\s*$",
            RegexOptions.Compiled);

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        /// <summary>POST api/consume/import/upload：上传文件、落盘、算哈希、建批次（状态 0）。
        /// WebAPI 2 走同步读 Request.Files（NetCore 版是 IFormFile 流式读），落盘与哈希口径一致。</summary>
        [HttpPost]
        [Route("upload")]
        [BsRequire("consume:import:create")]
        public IHttpActionResult Upload()
        {
            var context = System.Web.HttpContext.Current;
            if (context == null || context.Request.Files.Count == 0) return BsApi.BadRequest("请选择需要导入的文件");
            var file = context.Request.Files[0];
            if (file == null || file.ContentLength == 0) return BsApi.BadRequest("请选择需要导入的文件");
            if (file.ContentLength > MaxFileBytes) return BsApi.BadRequest("文件不得超过 20MB，请按日或按机拆分后再导入");

            var name = file.FileName ?? string.Empty;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext != ".dat" && ext != ".txt") return BsApi.BadRequest("只支持 .DAT 或 .TXT 文件");

            var root = System.Web.Hosting.HostingEnvironment.MapPath("~/App_Data");
            if (string.IsNullOrEmpty(root)) root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
            var folder = Path.Combine(root, "import", DateTime.Now.ToString("yyyyMM", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            var batchNo = NextBatchNo();
            var path = Path.Combine(folder, batchNo + ext);

            // 先原样落盘再算哈希，后续解析/入库都基于这份副本，避免源文件被移动后批次失效
            file.SaveAs(path);
            var hash = HashFile(path);

            var db = SqlAccess.Open();
            try
            {
                var exists = db.QuerySingle<ConsumeCodeRow>(
                    "SELECT TOP 1 Batch_No AS code, Operator AS name FROM dbo.BS_ImportBatch WHERE File_Hash = @hash AND Status = 4",
                    SqlSession.P("@hash", hash));
                if (exists != null && !ConsumeBiz.ParamBool(db, "Consume.Import.AllowDuplicate", false))
                    return BsApi.Fail((HttpStatusCode)409, "40907",
                        $"该文件已于此前成功导入（批次 {ConsumeBiz.Trim(exists.code)}，操作人 {ConsumeBiz.Trim(exists.name)}），如需强制重导请先取消该批次");

                var lines = CountLines(path);
                db.Exec(@"
    INSERT INTO dbo.BS_ImportBatch (Batch_No, File_Name, File_Hash, MOC_No, Row_Total, Status, Operator, Start_Time, File_Path)
    VALUES (@no, @name, @hash, NULL, @total, 0, @user, GETDATE(), @path)",
                    SqlSession.P("@no", batchNo),
                    SqlSession.P("@name", ConsumeBiz.Cut(name, 200)),
                    SqlSession.P("@hash", hash),
                    SqlSession.P("@total", lines),
                    SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                    SqlSession.P("@path", ConsumeBiz.Cut(path, 300)));

                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpImport, "BS_ImportBatch", null,
                    after: new { batchNo, fileName = name, hash, lines }, operatorNo: CurrentUser, remark: "上传导入文件");

                return BsApi.Ok(new
                {
                    batchNo,
                    fileName = name,
                    size = file.ContentLength,
                    lines,
                    fileHash = hash,
                    status = 0,
                    message = $"{name} 已上传，共 {lines} 行，请继续解析预览",
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/import/{batchNo}/parse：解析并预校验，结果落 BS_ImportItem，批次置 2。</summary>
        [HttpPost]
        [Route("{batchNo}/parse")]
        [BsRequire("consume:import:create")]
        public IHttpActionResult Parse(string batchNo)
        {
            var db = SqlAccess.Open();
            try
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");
                if (batch.status == 3 || batch.status == 4) return BsApi.Fail((HttpStatusCode)409, "40907", "该批次已执行，不能重复解析");
                if (string.IsNullOrWhiteSpace(batch.filePath) || !System.IO.File.Exists(batch.filePath))
                    return BsApi.Fail((HttpStatusCode)409, "40907", "上传的文件已不存在（可能超过保留期），请重新上传");

                var maxRows = ConsumeBiz.ParamInt(db, "Consume.Import.MaxRows", 50000);
                var lines = ReadText(batch.filePath).Replace("\r\n", "\n").Replace('\r', '\n')
                    .Split('\n').Select(item => item.TrimEnd()).Where(item => item.Length > 0).ToList();
                if (lines.Count == 0) return BsApi.BadRequest("文件内容为空");
                if (lines.Count > maxRows)
                    return BsApi.BadRequest($"文件 {lines.Count} 行，超过单批上限 {maxRows} 行，请按日或按机拆分");

                var settleDate = ConsumeBiz.SettleDate(db);
                var repasts = db.Query<ConsumeManualRepastRow>(
                    "SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime, ISNULL(Price, 0) AS price FROM dbo.SF_Repast ORDER BY Repast_No");
                var mocMap = LoadMocMap(db);
                var seen = new HashSet<string>(StringComparer.Ordinal);

                db.Begin();
                try
                {
                    db.Exec("DELETE FROM dbo.BS_ImportItem WHERE Batch_No = @no", SqlSession.P("@no", batchNo));
                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 1, Start_Time = GETDATE(), Error_Msg = NULL WHERE Batch_No = @no",
                        SqlSession.P("@no", batchNo));

                    var lineNo = 0;
                    var canImport = 0;
                    var skip = 0;
                    var fail = 0;

                    foreach (var raw in lines)
                    {
                        lineNo++;
                        var parsed = ParseLine(raw, out var parseError);
                        if (parsed == null)
                        {
                            InsertItem(db, batchNo, lineNo, raw, null, 3, parseError);
                            fail++;
                            continue;
                        }

                        parsed.personId = LookupPersonId(db, parsed.cardNo);
                        var result = 1;
                        string reason = null;

                        if (!mocMap.TryGetValue(parsed.mocRaw, out var mocNo))
                        {
                            result = 2;
                            reason = "机号未在终端机设置中找到（CS 按 485 地址匹配）";
                        }
                        else
                        {
                            parsed.mocNo = mocNo;
                        }

                        if (result == 1 && ConsumeBiz.IsSettled(settleDate, parsed.consumeTime.Value))
                        {
                            result = 2;
                            reason = $"早于结算日（{settleDate:yyyy-MM-dd}），已结算数据不能重复导入";
                        }

                        if (result == 1 && FindRepast(repasts, parsed.consumeTime.Value) == null)
                        {
                            result = 2;
                            reason = "时间不在任何餐别时段内，疑似时钟错乱";
                        }

                        if (result == 1 && seen.Contains(DupKey(parsed)))
                        {
                            result = 2;
                            reason = "批内重复行（卡号+时间+金额相同）";
                        }

                        if (result == 1 && DuplicateInDb(db, parsed))
                        {
                            result = 2;
                            reason = "库中已存在相同流水（同卡号+时间+金额）";
                        }

                        // 品种消费要能查到商品档案，否则 CS 会记 noWareID 并跳过
                        if (result == 1 && parsed.consumeMode == 4)
                        {
                            parsed.wareId = LookupWareId(db, parsed.wareCode);
                            if (!parsed.wareId.HasValue)
                            {
                                result = 2;
                                reason = "品种消费的商品编码在档案中不存在";
                            }
                        }

                        // 无人员卡：写 ST_NoPersonCard，不入流水（CS 同口径，V0706）
                        if (result == 1 && !parsed.personId.HasValue)
                        {
                            db.Exec(@"
    INSERT INTO dbo.ST_NoPersonCard (Card_No, DownLoad_Date, System_No, Consume_Time, Consume_Mode, Consume_Fund,
                                     Consume_Copy, Consume_TimeLen, Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No, Remark)
    VALUES (@card, GETDATE(), 'SF', @time, @mode, @fund, @copy, 0, 0, @repast, @ware, @moc, NULL, @remark)",
                                SqlSession.P("@card", ConsumeBiz.Cut(parsed.cardNo, 12)),
                                SqlSession.P("@time", parsed.consumeTime.Value),
                                SqlSession.P("@mode", parsed.consumeMode),
                                SqlSession.P("@fund", parsed.fund),
                                SqlSession.P("@copy", parsed.copies),
                                SqlSession.P("@repast", FindRepast(repasts, parsed.consumeTime.Value)?.repastNo),
                                SqlSession.P("@ware", parsed.wareId),
                                SqlSession.P("@moc", parsed.mocNo),
                                SqlSession.P("@remark", "U盘导入-卡号无人员"));
                            result = 2;
                            reason = "卡号未找到人员，已写入无人员卡表，开户后可重新导入";
                        }

                        // 假写卡的存款/取款 CS 只写本地日志不落库
                        if (result == 1 && parsed.fake && (parsed.consumeMode == 7 || parsed.consumeMode == 8 || parsed.consumeMode == 9 || parsed.consumeMode == 10))
                        {
                            result = 2;
                            reason = "假写卡的存取款 CS 不落库，按原口径跳过";
                        }

                        if (result == 1) parsed.target = TargetOf(parsed);
                        InsertItem(db, batchNo, lineNo, raw, parsed, result, reason);

                        if (result == 1)
                        {
                            seen.Add(DupKey(parsed));
                            canImport++;
                        }
                        else if (result == 2)
                        {
                            skip++;
                        }
                        else
                        {
                            fail++;
                        }
                    }

                    db.Exec(@"UPDATE dbo.BS_ImportBatch
       SET Status = 2, Row_Total = @total, Row_Success = @ok, Row_Skip = @skip, Row_Fail = @fail
     WHERE Batch_No = @no",
                        SqlSession.P("@total", lines.Count),
                        SqlSession.P("@ok", canImport),
                        SqlSession.P("@skip", skip),
                        SqlSession.P("@fail", fail),
                        SqlSession.P("@no", batchNo));

                    ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpImport, "BS_ImportBatch", null,
                        after: new { batchNo, total = lines.Count, canImport, skip, fail }, operatorNo: CurrentUser, remark: "解析导入文件");

                    db.Commit();

                    return BsApi.Ok(new
                    {
                        batchNo,
                        total = lines.Count,
                        canImport,
                        skipped = skip,
                        failed = fail,
                        status = 2,
                        confirmToken = ConsumeConfirmToken.IssueText(db, batchNo, CurrentUser, Purpose, 10),
                        expireMinutes = 10,
                        message = $"解析完成：可入库 {canImport} 行，跳过 {skip} 行，错误 {fail} 行",
                    });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 5, Error_Msg = @msg WHERE Batch_No = @no",
                        SqlSession.P("@msg", ConsumeBiz.Cut(ex.Message, 500)), SqlSession.P("@no", batchNo));
                    return BsApi.ServerError("解析失败：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/import/{batchNo}/items：逐行结果（可按 Result 过滤）。</summary>
        [HttpGet]
        [Route("{batchNo}/items")]
        [BsRequire("consume:import:view")]
        public IHttpActionResult Items(string batchNo, int? result = null, int page = 1, int pageSize = 100)
        {
            var db = SqlAccess.Open();
            try
            {
                var where = " WHERE Batch_No = @no";
                var parameters = new List<System.Data.SqlClient.SqlParameter> { SqlSession.P("@no", batchNo) };
                if (result.HasValue)
                {
                    where += " AND Result = @result";
                    parameters.Add(SqlSession.P("@result", result.Value));
                }

                var size = ConsumeBiz.ClampPageSize(pageSize, 100);
                var current = ConsumeBiz.ClampPage(page);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_ImportItem" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var items = db.Query<ConsumeImportItemRow>(@"
    SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.lineNo) AS __rn FROM (
    SELECT Item_ID AS itemId, Batch_No AS batchNo, Line_No AS lineNo, Raw_Text AS rawText, Card_No AS cardNo,
           Person_ID AS personId, Consume_Time AS consumeTime, Fund AS fund, Mode AS mode, Data_Type AS dataType,
           Result AS result, Reason AS reason, Target_ID AS targetId
      FROM dbo.BS_ImportItem" + where + @"
    ) q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (current - 1) * size),
                        SqlSession.P("@take", size),
                    }).ToArray());

                return BsApi.Ok(new { total, page = current, pageSize = size, items, batch = LoadBatch(db, batchNo) });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/import/{batchNo}/confirm：整批入库（文档 7.6，失败整批回滚）。</summary>
        [HttpPost]
        [Route("{batchNo}/confirm")]
        [BsRequire("consume:import:create")]
        public IHttpActionResult Confirm(string batchNo, ConsumeImportConfirmRequest request)
        {
            var db = SqlAccess.Open();
            var traceId = ConsumeBiz.TraceId();
            try
            {
                var hit = ConsumeBizLog.FindSuccess(db, traceId, ConsumeBizLog.OpImport);
                if (hit != null) return BsApi.Ok(new { batchNo, traceId, idempotent = true, message = "该批已处理" });

                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");
                if (batch.status == 4) return BsApi.Fail((HttpStatusCode)409, "40907", "该批次已入库，不能重复执行");
                if (batch.status != 2) return BsApi.Fail((HttpStatusCode)409, "40907", "请先完成解析预览再确认入库");
                if (request == null || request.amountConfirmed != true) return BsApi.BadRequest("请先核对金额合计并勾选确认");
                if (!ConsumeConfirmToken.ValidateText(db, request.confirmToken, batchNo, CurrentUser, Purpose))
                    return BsApi.Fail((HttpStatusCode)409, "40907", "确认码已过期，请重新解析获取");

                // 同一时刻只允许一个批次处于执行中（文档 12.2）
                var running = db.QuerySingle<ConsumeCodeRow>(
                    "SELECT TOP 1 Batch_No AS code, Operator AS name FROM dbo.BS_ImportBatch WHERE Status = 3");
                if (running != null && ConsumeBiz.Trim(running.code) != batchNo)
                    return BsApi.Fail((HttpStatusCode)409, "40907", $"批次 {ConsumeBiz.Trim(running.code)} 正在执行，请等待完成后再确认");

                var items = LoadItems(db, batchNo, 0);
                if (items.Count == 0) return BsApi.BadRequest("没有可入库的明细，请重新解析");

                db.Begin();
                try
                {
                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 3, Start_Time = GETDATE() WHERE Batch_No = @no",
                        SqlSession.P("@no", batchNo));

                    var consumeCount = 0;
                    var fakeCount = 0;
                    var supplyCount = 0;
                    var takeCount = 0;
                    var transferCount = 0;
                    var deltas = new Dictionary<int, decimal>();
                    var running2 = new Dictionary<int, decimal>();
                    // 卡上余额快照与卡类别：IC 卡流水 Card_Balance 取卡上余额，ID 卡与库余额相同
                    var icRunning = new Dictionary<int, decimal>();
                    var isIcCache = new Dictionary<int, bool>();

                    foreach (var item in items)
                    {
                        if (!item.personId.HasValue || !item.consumeTime.HasValue) continue;
                        var personId = item.personId.Value;
                        var fund = item.fund ?? 0m;
                        var mode = item.mode ?? 0;
                        var dataType = item.dataType ?? 0;
                        var mocNo = MocOf(item, db);
                        var repastNo = RepastOf(item, db);
                        if (!running2.ContainsKey(personId))
                        {
                            var cardRow0 = ConsumeCard.Get(db, personId);
                            running2[personId] = cardRow0?.cardBalance ?? 0m;
                            icRunning[personId] = cardRow0?.icBalance ?? 0m;
                            isIcCache[personId] = cardRow0 != null && ConsumeCardWrite.IsIcCard(db, cardRow0);
                        }
                        var balance = running2[personId];

                        if ((mode == 7 || mode == 8))
                        {
                            db.Exec(@"
    INSERT INTO dbo.ST_SupplyFund (Person_ID, Supply_Date, Supply_Fund, Card_Balance, Data_Type, MOC_No, User_No, Remark)
    VALUES (@person, @time, @fund, @balance, @dataType, @moc, @user, @remark)",
                                SqlSession.P("@person", personId),
                                SqlSession.P("@time", item.consumeTime.Value),
                                SqlSession.P("@fund", fund),
                                SqlSession.P("@balance", balance + fund),
                                SqlSession.P("@dataType", dataType),
                                SqlSession.P("@moc", mocNo),
                                SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                                SqlSession.P("@remark", "U盘导入"));
                            supplyCount++;
                            AddDelta(deltas, personId, fund);
                            running2[personId] = balance + fund;

                            // 小账户：CS 同时写一条 ST_TransferAccount（扣），两条相抵
                            if (SmallAccountFlag(item))
                            {
                                db.Exec(@"
    INSERT INTO dbo.ST_TransferAccount (Person_ID, Transfer_Date, Transfer_Fund, Card_Balance, MOC_No, User_No, Remark)
    VALUES (@person, @time, @fund, @balance, @moc, @user, @remark)",
                                    SqlSession.P("@person", personId),
                                    SqlSession.P("@time", item.consumeTime.Value),
                                    SqlSession.P("@fund", fund),
                                    SqlSession.P("@balance", balance + fund),
                                    SqlSession.P("@moc", mocNo),
                                    SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                                    SqlSession.P("@remark", "U盘导入-转小账户"));
                                transferCount++;
                                AddDelta(deltas, personId, -fund);
                                running2[personId] = balance;
                            }
                        }
                        else if ((mode == 9 || mode == 10))
                        {
                            db.Exec(@"
    INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, Card_Balance, MOC_No, User_No, Remark)
    VALUES (@person, @time, @fund, @balance, @moc, @user, @remark)",
                                SqlSession.P("@person", personId),
                                SqlSession.P("@time", item.consumeTime.Value),
                                SqlSession.P("@fund", fund),
                                SqlSession.P("@balance", balance - fund),
                                SqlSession.P("@moc", mocNo),
                                SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                                SqlSession.P("@remark", "U盘导入"));
                            takeCount++;
                            AddDelta(deltas, personId, -fund);
                            running2[personId] = balance - fund;
                        }
                        else if (dataType == 5)
                        {
                            // 假写卡（Data_Type=5）：Before_Fund 必须写 0（CS 2007.3.15 的修正），且不扣卡余额
                            db.Exec(@"
    INSERT INTO dbo.XF_ConsumeFake
          (Person_ID, System_No, Consume_Mode, Consume_Time, Before_Fund, Consume_Fund, Consume_Copy, Consume_TimeLen,
           Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No, Card_Balance, DB_Balance, Card_SmallAccount, Data_Type, Download_Time)
    VALUES (@person, 'SF', @mode, @time, 0, @fund, 1, 0, 0, @repast, @ware, @moc, NULL, @balance, @balance, 0, @dataType, GETDATE())",
                                SqlSession.P("@person", personId),
                                SqlSession.P("@mode", mode),
                                SqlSession.P("@time", item.consumeTime.Value),
                                SqlSession.P("@fund", fund),
                                SqlSession.P("@repast", repastNo),
                                SqlSession.P("@ware", WareOf(item, db)),
                                SqlSession.P("@moc", mocNo),
                                SqlSession.P("@balance", balance),
                                SqlSession.P("@dataType", dataType));
                            fakeCount++;
                        }
                        else
                        {
                            // 字段口径：Before_Fund=本条流水消费金额；Card_Balance=消费后卡上余额（IC 取 IC_Balance-fund，ID 取库余额）；DB_Balance=消费后库余额
                            var dbBalanceAfter = balance - fund;
                            var cardBalanceAfter = isIcCache[personId] ? icRunning[personId] - fund : dbBalanceAfter;
                            db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund, Consume_Copy, Consume_TimeLen,
           Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No, Card_Balance, DB_Balance, Card_SmallAccount,
           Data_Type, Remark, Download_Time, BS_Biz_Type, BS_Batch_No, BS_Op_User)
    VALUES (@person, 'SF', @mode, @time, @fund, @fund, @copies, 0, 0, @repast, @ware, @moc, NULL, @cardAfter, @dbAfter, 0,
            @dataType, N'U盘导入', GETDATE(), 3, @batch, @user)",
                                SqlSession.P("@person", personId),
                                SqlSession.P("@mode", mode),
                                SqlSession.P("@time", item.consumeTime.Value),
                                SqlSession.P("@fund", fund),
                                SqlSession.P("@copies", CopiesOf(item)),
                                SqlSession.P("@repast", repastNo),
                                SqlSession.P("@ware", WareOf(item, db)),
                                SqlSession.P("@moc", mocNo),
                                SqlSession.P("@cardAfter", cardBalanceAfter),
                                SqlSession.P("@dbAfter", dbBalanceAfter),
                                SqlSession.P("@dataType", dataType),
                                SqlSession.P("@batch", batchNo),
                                SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)));
                            var newId = db.ScalarInt("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");
                            db.Exec("UPDATE dbo.BS_ImportItem SET Result = 1, Target_ID = @id WHERE Item_ID = @item",
                                SqlSession.P("@id", newId), SqlSession.P("@item", item.itemId));
                            consumeCount++;
                            AddDelta(deltas, personId, -fund);
                            running2[personId] = balance - fund;
                            icRunning[personId] = icRunning[personId] - fund;
                        }

                        if ((mode == 7 || mode == 8 || mode == 9 || mode == 10) || dataType == 5)
                            db.Exec("UPDATE dbo.BS_ImportItem SET Result = 1 WHERE Item_ID = @item",
                                SqlSession.P("@item", item.itemId));
                    }

                    // 余额按人员聚合后一次性更新（文档 7.6）
                    foreach (var pair in deltas)
                        ConsumeCard.Adjust(db, pair.Key, pair.Value, 0m);

                    db.Exec(@"UPDATE dbo.BS_ImportBatch
       SET Status = 4, Row_Success = @ok, End_Time = GETDATE()
     WHERE Batch_No = @no",
                        SqlSession.P("@ok", consumeCount + fakeCount + supplyCount + takeCount),
                        SqlSession.P("@no", batchNo));

                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpImport, "BS_ImportBatch", null,
                        after: new { batchNo, consumeCount, fakeCount, supplyCount, takeCount, transferCount, persons = deltas.Count },
                        operatorNo: CurrentUser, remark: "U盘导入入库");

                    db.Commit();

                    return BsApi.Ok(new
                    {
                        batchNo,
                        status = 4,
                        consumeCount,
                        fakeCount,
                        supplyCount,
                        takeCount,
                        transferCount,
                        personCount = deltas.Count,
                        traceId,
                        message = $"入库完成：消费 {consumeCount} 笔、假写卡 {fakeCount} 笔、存款 {supplyCount} 笔、取款 {takeCount} 笔",
                    });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 5, Error_Msg = @msg, End_Time = GETDATE() WHERE Batch_No = @no",
                        SqlSession.P("@msg", ConsumeBiz.Cut(ex.Message, 500)), SqlSession.P("@no", batchNo));
                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpImport, "BS_ImportBatch", null,
                        success: false, errorCode: "50001", errorMsg: ex.Message, operatorNo: CurrentUser, remark: "导入入库失败");
                    return BsApi.ServerError("入库失败，整批已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/import/{batchNo}/cancel：取消解析或回滚已入库批次（24 小时内）。</summary>
        [HttpPost]
        [Route("{batchNo}/cancel")]
        [BsRequire("consume:import:create")]
        public IHttpActionResult Cancel(string batchNo)
        {
            var db = SqlAccess.Open();
            try
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");
                if (batch.status == 6) return BsApi.Fail((HttpStatusCode)409, "40909", "该批次已取消");
                if (batch.status == 0 || batch.status == 1 || batch.status == 2 || batch.status == 5)
                {
                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 6, End_Time = GETDATE(), Error_Msg = N'人工取消' WHERE Batch_No = @no",
                        SqlSession.P("@no", batchNo));
                    return BsApi.Ok(new { batchNo, status = 6, message = "批次已取消" });
                }

                if (batch.endTime.HasValue && (DateTime.Now - batch.endTime.Value).TotalHours > 24)
                    return BsApi.Fail((HttpStatusCode)409, "40909", "超过 24 小时的回滚窗口，请走冲正处理");

                var items = LoadItems(db, batchNo, 1);
                db.Begin();
                try
                {
                    var deltas = new Dictionary<int, decimal>();
                    var reversed = 0;
                    foreach (var item in items)
                    {
                        if (!item.personId.HasValue) continue;
                        var fund = item.fund ?? 0m;
                        var mode = item.mode ?? 0;
                        var dataType = item.dataType ?? 0;
                        if ((mode == 7 || mode == 8))
                        {
                            AddDelta(deltas, item.personId.Value, -fund);
                            if (SmallAccountFlag(item)) AddDelta(deltas, item.personId.Value, fund);
                        }
                        else if ((mode == 9 || mode == 10))
                        {
                            AddDelta(deltas, item.personId.Value, fund);
                        }
                        else if (dataType == 5)
                        {
                            // 假写卡（Data_Type=5）未动余额，回滚只清记录
                            db.Exec("DELETE FROM dbo.XF_ConsumeFake WHERE Person_ID = @p AND Consume_Time = @t AND Consume_Fund = @f",
                                SqlSession.P("@p", item.personId.Value),
                                SqlSession.P("@t", item.consumeTime),
                                SqlSession.P("@f", fund));
                        }
                        else if (item.targetId.HasValue)
                        {
                            db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund, Consume_Copy, Consume_TimeLen,
           Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No, Card_Balance, DB_Balance, Card_SmallAccount,
           Data_Type, Remark, BS_Biz_Type, BS_Batch_No, BS_Op_User)
    SELECT Person_ID, System_No, Consume_Mode, GETDATE(), -Consume_Fund, -Consume_Fund, 0, 0, 0, Repast_No, Ware_ID, MOC_No, NULL,
           Card_Balance + Consume_Fund, ISNULL(DB_Balance, Card_Balance) + Consume_Fund, 0, 3, N'导入回滚', 3, @batch, @user
  FROM dbo.XF_Consume WHERE ID_Key = @id",
                                SqlSession.P("@batch", batchNo),
                                SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                                SqlSession.P("@id", item.targetId.Value));
                            AddDelta(deltas, item.personId.Value, fund);
                            reversed++;
                        }

                        if ((mode == 7 || mode == 8 || mode == 9 || mode == 10))
                        {
                            // 存款/取款/转账的回滚：按原额写反向记录（这三张表本身允许负数）
                            if ((mode == 7 || mode == 8))
                                db.Exec(@"INSERT INTO dbo.ST_SupplyFund (Person_ID, Supply_Date, Supply_Fund, Card_Balance, Data_Type, MOC_No, User_No, Remark)
    VALUES (@p, GETDATE(), -@f, 0, 9, NULL, @u, N'导入回滚')",
                                    SqlSession.P("@p", item.personId.Value), SqlSession.P("@f", fund), SqlSession.P("@u", ConsumeBiz.Cut(CurrentUser, 20)));
                            else
                                db.Exec(@"INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, Card_Balance, MOC_No, User_No, Remark)
    VALUES (@p, GETDATE(), -@f, 0, NULL, @u, N'导入回滚')",
                                    SqlSession.P("@p", item.personId.Value), SqlSession.P("@f", fund), SqlSession.P("@u", ConsumeBiz.Cut(CurrentUser, 20)));
                            reversed++;
                        }
                    }

                    foreach (var pair in deltas) ConsumeCard.Adjust(db, pair.Key, pair.Value, 0m);

                    db.Exec("UPDATE dbo.BS_ImportBatch SET Status = 6, End_Time = GETDATE(), Error_Msg = N'已回滚' WHERE Batch_No = @no",
                        SqlSession.P("@no", batchNo));

                    ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpImport, "BS_ImportBatch", null,
                        after: new { batchNo, reversed, persons = deltas.Count }, operatorNo: CurrentUser, remark: "导入批次回滚");

                    db.Commit();
                    return BsApi.Ok(new { batchNo, status = 6, reversed, personCount = deltas.Count, message = "批次已回滚，余额已恢复" });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    return BsApi.ServerError("回滚失败，数据库已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/import/batches：批次列表（默认近 30 天）。</summary>
        [HttpGet]
        [Route("batches")]
        [BsRequire("consume:import:view")]
        public IHttpActionResult Batches(DateTime? beginTime = null, DateTime? endTime = null, int? status = null,
            string keyword = null, int page = 1, int pageSize = 50)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = beginTime ?? DateTime.Today.AddDays(-30);
                var end = endTime ?? DateTime.Now;
                var where = " WHERE b.Start_Time >= @begin AND b.Start_Time <= @end2";
                var parameters = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end2", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end),
                };
                if (status.HasValue)
                {
                    where += " AND b.Status = @status";
                    parameters.Add(SqlSession.P("@status", status.Value));
                }
                var key = ConsumeBiz.Trim(keyword);
                if (key.Length > 0)
                {
                    where += " AND (b.Batch_No LIKE @key OR b.File_Name LIKE @key)";
                    parameters.Add(SqlSession.P("@key", "%" + key + "%"));
                }

                var size = ConsumeBiz.ClampPageSize(pageSize);
                var current = ConsumeBiz.ClampPage(page);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_ImportBatch b" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var items = db.Query<ConsumeImportBatchRow>(@"
    SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.batchNo DESC) AS __rn FROM (
    SELECT b.Batch_No AS batchNo, b.File_Name AS fileName, b.File_Hash AS fileHash, b.MOC_No AS mocNo,
           b.Row_Total AS rowTotal, b.Row_Success AS rowSuccess, b.Row_Fail AS rowFail, b.Row_Skip AS rowSkip,
           b.Status AS status, b.Operator AS operatorNo, b.Start_Time AS startTime, b.End_Time AS endTime,
           b.Error_Msg AS errorMsg, b.File_Path AS filePath
      FROM dbo.BS_ImportBatch b" + where + @"
    ) q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (current - 1) * size),
                        SqlSession.P("@take", size),
                    }).ToArray());

                foreach (var item in items) item.statusText = StatusText(item.status);
                return BsApi.Ok(new { total, page = current, pageSize = size, items });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/import/{batchNo}/export：导出批次明细（含失败原因）。</summary>
        [HttpPost]
        [Route("{batchNo}/export")]
        [BsRequire("consume:import:export")]
        public IHttpActionResult Export(string batchNo)
        {
            var db = SqlAccess.Open();
            try
            {
                var batch = LoadBatch(db, batchNo);
                if (batch == null) return BsApi.NotFound("批次不存在");

                var items = LoadItems(db, batchNo, null);
                var csv = new StringBuilder();
                csv.AppendLine("行号,卡号,人员,时间,金额,模式,数据类型,结果,原因,原始行");
                foreach (var item in items)
                {
                    csv.AppendLine(string.Join(",",
                        item.lineNo.ToString(CultureInfo.InvariantCulture),
                        Csv(item.cardNo),
                        item.personId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                        item.consumeTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
                        (item.fund ?? 0).ToString("0.00", CultureInfo.InvariantCulture),
                        (item.mode ?? 0).ToString(CultureInfo.InvariantCulture),
                        (item.dataType ?? 0).ToString(CultureInfo.InvariantCulture),
                        ItemResultText(item.result),
                        Csv(item.reason), Csv(item.rawText)));
                }

                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "BS_ImportItem", null,
                    after: new { batchNo, rows = items.Count }, operatorNo: CurrentUser, remark: "导出导入批次明细");

                var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
                return ResponseMessage(BsConsumeFile.Content(bytes, "text/csv", "导入明细_" + batchNo + ".csv"));
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 解析实现 ---------------- */

        private sealed class ParsedLine
        {
            public string mocRaw = string.Empty;
            public string mocNo;
            public int rawMode;
            public int consumeMode;
            public bool fake;
            public bool correct;
            public bool smallAccount;
            public string optCard;
            public string cardNo;
            public decimal balance;
            public DateTime? consumeTime;
            public decimal fund;
            public int copies = 1;
            public string wareCode;
            public int? wareId;
            public int? personId;
            public string target;

            /// <summary>
            /// Data_Type 按 CS 权威语义：0正常消费、1手工补消费、2硬件纠错、3软件纠错、
            /// 4纠错后消费、5假写卡（uSFConsumeRpt.pas fi_DataType=5）、7未结算时长。
            /// U盘导入文件的 mode 高位 bit6=假写卡、bit7=纠错仅用于分流；落库时假写卡写 5，纠错写 2，其余 0。
            /// </summary>
            public int dataType => fake ? 5 : correct ? 2 : 0;
        }

        /// <summary>
        /// 逐行解析。字段顺序来自 uImportConsume.pas：机号 模式 操作员卡号 卡号 卡余额 时间(19) 金额，
        /// 之后按模式追加：品种=份数+商品编码；存取款=出纳员卡号+账户标志；其余=份数。
        /// </summary>
        private static ParsedLine ParseLine(string raw, out string error)
        {
            error = null;
            var match = LineRegex.Match(raw);
            if (!match.Success)
            {
                error = "字段不足 8 段，或时间不是 19 位格式（yyyy-MM-dd HH:mm:ss）";
                return null;
            }

            if (!int.TryParse(match.Groups["mode"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawMode))
            {
                error = "模式字段不是整数";
                return null;
            }

            var timeText = Regex.Replace(match.Groups["time"].Value, @"\s+", " ");
            if (!DateTime.TryParseExact(timeText, new[] { "yyyy-M-d H:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy-M-d HH:mm:ss", "yyyy-MM-dd H:mm:ss" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                error = "时间无法解析";
                return null;
            }

            if (!decimal.TryParse(match.Groups["fund"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var fund))
            {
                error = "金额无法解析";
                return null;
            }

            decimal.TryParse(match.Groups["balance"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var balance);

            var parsed = new ParsedLine
            {
                mocRaw = match.Groups["moc"].Value.Trim(),
                rawMode = rawMode,
                consumeMode = rawMode & 0x0F,
                fake = (rawMode & 64) == 64,
                correct = (rawMode & 128) == 128,
                optCard = match.Groups["opt"].Value.Trim(),
                cardNo = match.Groups["card"].Value.Trim(),
                balance = balance,
                consumeTime = time,
                fund = fund,
            };

            var rest = (match.Groups["rest"].Value ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parsed.consumeMode == 4)
            {
                if (rest.Length >= 1 && int.TryParse(rest[0], out var copies)) parsed.copies = Math.Max(1, copies);
                if (rest.Length >= 2) parsed.wareCode = rest[1];
            }
            else if ((parsed.consumeMode == 7 || parsed.consumeMode == 8 || parsed.consumeMode == 9 || parsed.consumeMode == 10))
            {
                if (rest.Length >= 1) parsed.optCard = rest[0];
                parsed.smallAccount = rest.Length >= 2 && rest[1].StartsWith("1", StringComparison.Ordinal);
            }
            else if (rest.Length >= 1 && int.TryParse(rest[0], out var copies))
            {
                parsed.copies = Math.Max(1, copies);
            }

            return parsed;
        }

        private static string TargetOf(ParsedLine line)
        {
            if ((line.consumeMode == 7 || line.consumeMode == 8)) return line.smallAccount ? "ST_TransferAccount" : "ST_SupplyFund";
            if ((line.consumeMode == 9 || line.consumeMode == 10)) return "ST_TakeFund";
            return line.fake ? "XF_ConsumeFake" : "XF_Consume";
        }

        private static string DupKey(ParsedLine line) => string.Join("|",
            line.cardNo ?? string.Empty,
            line.consumeTime?.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) ?? string.Empty,
            line.fund.ToString("0.00", CultureInfo.InvariantCulture));

        private static bool DuplicateInDb(SqlSession db, ParsedLine line)
        {
            if (string.IsNullOrWhiteSpace(line.cardNo)) return false;
            return db.ScalarInt(@"
    SELECT COUNT(1) FROM dbo.XF_Consume c
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
     WHERE p.Card_No = @card AND c.Consume_Fund = @fund AND c.Consume_Time = @time",
                SqlSession.P("@card", line.cardNo),
                SqlSession.P("@fund", line.fund),
                SqlSession.P("@time", line.consumeTime)) > 0;
        }

        private static int? LookupPersonId(SqlSession db, string cardNo)
        {
            var no = ConsumeBiz.Trim(cardNo);
            if (no.Length == 0) return null;
            var value = db.Scalar("SELECT TOP 1 Person_ID FROM dbo.ST_Person WHERE Card_No = @no AND ISNULL(Is_Del, 0) = 0",
                SqlSession.P("@no", no));
            return value == null ? (int?)null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static int? LookupWareId(SqlSession db, string wareNo)
        {
            var no = ConsumeBiz.Trim(wareNo);
            if (no.Length == 0) return null;
            var value = db.Scalar("SELECT TOP 1 Ware_ID FROM dbo.XF_WareInfo WHERE Ware_No = @no", SqlSession.P("@no", no));
            return value == null ? (int?)null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static ConsumeManualRepastRow FindRepast(List<ConsumeManualRepastRow> repasts, DateTime time)
        {
            var clock = time.ToString("HH:mm", CultureInfo.InvariantCulture);
            return repasts.FirstOrDefault(item =>
                string.CompareOrdinal((item.bgnTime ?? "00:00").Trim(), clock) <= 0 &&
                string.CompareOrdinal((item.endTime ?? "23:59").Trim(), clock) >= 0);
        }

        private static Dictionary<string, string> LoadMocMap(SqlSession db)
        {
            var rows = db.Query<ConsumeCodeRow>(
                "SELECT CONVERT(varchar(20), ISNULL(Addr485, 0)) AS code, MOC_No AS name FROM dbo.ST_MOC WHERE System_No = 'SF'");
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var key = ConsumeBiz.Trim(row.code);
                if (key.Length == 0 || map.ContainsKey(key)) continue;
                map[key] = ConsumeBiz.Trim(row.name);
            }
            return map;
        }

        private void InsertItem(SqlSession db, string batchNo, int lineNo, string raw, ParsedLine parsed, int result, string reason)
        {
            db.Exec(@"
    INSERT INTO dbo.BS_ImportItem (Batch_No, Line_No, Raw_Text, Card_No, Person_ID, Consume_Time, Fund, Mode, Data_Type, Result, Reason)
    VALUES (@batch, @line, @raw, @card, @person, @time, @fund, @mode, @dataType, @result, @reason)",
                SqlSession.P("@batch", batchNo),
                SqlSession.P("@line", lineNo),
                SqlSession.P("@raw", ConsumeBiz.Cut(raw, 500)),
                SqlSession.P("@card", ConsumeBiz.Cut(parsed?.cardNo, 20)),
                SqlSession.P("@person", parsed?.personId),
                SqlSession.P("@time", parsed?.consumeTime),
                SqlSession.P("@fund", parsed?.fund),
                SqlSession.P("@mode", parsed?.consumeMode),
                SqlSession.P("@dataType", parsed == null ? 0 : parsed.dataType),
                SqlSession.P("@result", result),
                SqlSession.P("@reason", ConsumeBiz.Cut(reason, 200)));
        }

        private static List<ConsumeImportItemRow> LoadItems(SqlSession db, string batchNo, int? result)
        {
            var where = " WHERE Batch_No = @no";
            var parameters = new List<System.Data.SqlClient.SqlParameter> { SqlSession.P("@no", batchNo) };
            if (result.HasValue)
            {
                where += " AND Result = @result";
                parameters.Add(SqlSession.P("@result", result.Value));
            }
            return db.Query<ConsumeImportItemRow>(@"
    SELECT Item_ID AS itemId, Batch_No AS batchNo, Line_No AS lineNo, Raw_Text AS rawText, Card_No AS cardNo,
           Person_ID AS personId, Consume_Time AS consumeTime, Fund AS fund, Mode AS mode, Data_Type AS dataType,
           Result AS result, Reason AS reason, Target_ID AS targetId
      FROM dbo.BS_ImportItem" + where + " ORDER BY Line_No", parameters.ToArray());
        }

        /// <summary>读文本：先按 UTF-8 严格解码，失败退到 Latin1（导入文件为 ASCII 数字与时间，两种编码都不丢字段）。</summary>
        private static string ReadText(string path)
        {
            var bytes = System.IO.File.ReadAllBytes(path);
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(28591).GetString(bytes);
            }
        }

        private static int CountLines(string path)
        {
            var count = 0;
            foreach (var line in System.IO.File.ReadLines(path))
                if (!string.IsNullOrWhiteSpace(line)) count++;
            return count;
        }

        private static string HashFile(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var stream = System.IO.File.OpenRead(path))
            {
                var bytes = sha.ComputeHash(stream);
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string NextBatchNo()
        {
            return "IM" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) +
                   ConsumeRules.RandomSeed.Next(100, 999).ToString(CultureInfo.InvariantCulture);
        }

        private static void AddDelta(Dictionary<int, decimal> deltas, int personId, decimal delta)
        {
            deltas.TryGetValue(personId, out var current);
            deltas[personId] = current + delta;
        }

        private static bool SmallAccountFlag(ConsumeImportItemRow item)
        {
            var parts = (item.rawText ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 10 && parts[9].StartsWith("1", StringComparison.Ordinal);
        }

        private static int CopiesOf(ConsumeImportItemRow item)
        {
            var parts = (item.rawText ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 9) return 1;
            return int.TryParse(parts[8], out var copies) && copies > 0 ? copies : 1;
        }

        private static object WareOf(ConsumeImportItemRow item, SqlSession db)
        {
            var parts = (item.rawText ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if ((item.mode ?? 0) != 4 || parts.Length < 9) return null;
            return db.Scalar("SELECT TOP 1 Ware_ID FROM dbo.XF_WareInfo WHERE Ware_No = @no", SqlSession.P("@no", parts[8]));
        }

        private static object MocOf(ConsumeImportItemRow item, SqlSession db)
        {
            var parts = (item.rawText ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;
            return db.Scalar(
                "SELECT TOP 1 MOC_No FROM dbo.ST_MOC WHERE System_No = 'SF' AND CONVERT(varchar(20), ISNULL(Addr485, 0)) = @code",
                SqlSession.P("@code", parts[0]));
        }

        private static object RepastOf(ConsumeImportItemRow item, SqlSession db)
        {
            if (!item.consumeTime.HasValue) return null;
            var clock = item.consumeTime.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
            return db.Scalar(@"SELECT TOP 1 Repast_No FROM dbo.SF_Repast
     WHERE Bgn_Time <= @now AND End_Time >= @now ORDER BY Repast_No", SqlSession.P("@now", clock));
        }

        private static string Csv(string value)
        {
            var text = (value ?? string.Empty).Replace("\"", "\"\"");
            return text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + text + "\"" : text;
        }

        private static string ItemResultText(int result)
        {
            switch (result)
            {
                case 0: return "待入库";
                case 1: return "已入库";
                case 2: return "跳过";
                case 3: return "错误";
                default: return "未知";
            }
        }

        private static string StatusText(int status)
        {
            switch (status)
            {
                case 0: return "待解析";
                case 1: return "解析中";
                case 2: return "待确认";
                case 3: return "执行中";
                case 4: return "已完成";
                case 5: return "失败";
                case 6: return "已取消";
                default: return "未知";
            }
        }

        private ConsumeImportBatchRow LoadBatch(SqlSession db, string batchNo)
        {
            var batch = db.QuerySingle<ConsumeImportBatchRow>(@"
    SELECT b.Batch_No AS batchNo, b.File_Name AS fileName, b.File_Hash AS fileHash, b.MOC_No AS mocNo,
           b.Row_Total AS rowTotal, b.Row_Success AS rowSuccess, b.Row_Fail AS rowFail, b.Row_Skip AS rowSkip,
           b.Status AS status, b.Operator AS operatorNo, b.Start_Time AS startTime, b.End_Time AS endTime,
           b.Error_Msg AS errorMsg, b.File_Path AS filePath
      FROM dbo.BS_ImportBatch b WHERE b.Batch_No = @no", SqlSession.P("@no", batchNo));
            if (batch != null) batch.statusText = StatusText(batch.status);
            return batch;
        }
    }

    public class ConsumeImportConfirmRequest
    {
        public string confirmToken { get; set; }
        public bool? amountConfirmed { get; set; }
    }

    public class ConsumeImportBatchRow
    {
        public string batchNo { get; set; } = string.Empty;
        public string fileName { get; set; }
        public string fileHash { get; set; }
        public string mocNo { get; set; }
        public int rowTotal { get; set; }
        public int rowSuccess { get; set; }
        public int rowFail { get; set; }
        public int rowSkip { get; set; }
        public int status { get; set; }
        public string statusText { get; set; }
        public string operatorNo { get; set; }
        public DateTime? startTime { get; set; }
        public DateTime? endTime { get; set; }
        public string errorMsg { get; set; }
        public string filePath { get; set; }
    }

    public class ConsumeImportItemRow
    {
        public long itemId { get; set; }
        public string batchNo { get; set; }
        public int lineNo { get; set; }
        public string rawText { get; set; }
        public string cardNo { get; set; }
        public int? personId { get; set; }
        public DateTime? consumeTime { get; set; }
        public decimal? fund { get; set; }
        public int? mode { get; set; }
        public int? dataType { get; set; }
        public int result { get; set; }
        public string reason { get; set; }
        public long? targetId { get; set; }
    }

}
