using System.Collections.Generic;
using System.Data.SqlClient;
using System.Data;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Linq;
using System.Globalization;
using System;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 消费管理-基础资料的公共规则集合。
    /// 校验顺序固定为“必填 → 格式 → 存在性 → 唯一性 → 引用”（文档 4.3），
    /// 因此这里只提供单项判定，由调用方按该顺序串起来，保证错误提示只报第一条命中的问题。
    /// </summary>
    public static class ConsumeRules
    {
        /// <summary>下发批次号等需要随机后缀的场景统一走这里（.NET Framework 无 Random.Shared）。</summary>
        public static readonly Random RandomSeed = new Random();

        public static string Trim(string value) => (value ?? string.Empty).Trim();

        /// <summary>全角空格与普通空格一起去掉，用于名称比较（文档 V402 忽略空格）。</summary>
        public static string TrimName(string value) =>
            (value ?? string.Empty).Replace('\u3000', ' ').Trim();

        public static string Cut(string value, int length)
        {
            var text = Trim(value);
            return text.Length <= length ? text : text.Substring(0, length);
        }

        /// <summary>
        /// CS 基础表的 varchar(n) 按字节计长，中文在 Chinese_PRC 排序规则下占 2 字节。
        /// 页面用“字符数”校验会放过 20 个汉字（实际 40 字节），入库时抛“将截断字符串或二进制数据”。
        /// 这里按非 ASCII 占 2 字节估算，与现场 CS 库口径一致。
        /// </summary>
        public static int DbLen(string value)
        {
            var text = Trim(value);
            var len = 0;
            foreach (var c in text) len += c > 127 ? 2 : 1;
            return len;
        }

        /// <summary>按 CS varchar 字节上限截断，避免写库时整批回滚。</summary>
        public static string CutDb(string value, int maxBytes)
        {
            var text = Trim(value);
            var len = 0;
            var end = 0;
            foreach (var c in text)
            {
                var width = c > 127 ? 2 : 1;
                if (len + width > maxBytes) break;
                len += width;
                end++;
            }
            return end == text.Length ? text : text.Substring(0, end);
        }

        public static int ClampPage(int page) => page < 1 ? 1 : page;

        public static int ClampPageSize(int pageSize, int fallback = 20)
        {
            if (pageSize <= 0) return fallback;
            if (pageSize > 500) return 500;
            return pageSize;
        }

        /// <summary>HH:MM 24 小时制。CS 历史上存在 8:00 这类写法，读取时补零、写入时统一规范化。</summary>
        public static bool IsValidTime(string value)
        {
            var text = Trim(value);
            if (text.Length != 5 || text[2] != ':') return false;
            if (!int.TryParse(text.Substring(0, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour)) return false;
            if (!int.TryParse(text.Substring(3, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minute)) return false;
            return hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59;
        }

        /// <summary>把 8:00 / 0800 / 8：00 一律规范为 08:00；无法解析时返回空串。</summary>
        public static string NormTime(string value)
        {
            var text = Trim(value).Replace('：', ':');
            if (text.Length == 0) return string.Empty;
            var parts = text.Split(':');
            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minute)
                && hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59)
            {
                return hour.ToString("00", CultureInfo.InvariantCulture) + ":" + minute.ToString("00", CultureInfo.InvariantCulture);
            }
            if (text.Length == 4
                && int.TryParse(text.Substring(0, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out hour)
                && int.TryParse(text.Substring(2, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out minute)
                && hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59)
            {
                return hour.ToString("00", CultureInfo.InvariantCulture) + ":" + minute.ToString("00", CultureInfo.InvariantCulture);
            }
            return string.Empty;
        }

        /// <summary>时段重叠检测：统一折算成当日分钟数再比较（文档 V913）。</summary>
        public static int TimeMinutes(string value)
        {
            var text = NormTime(value);
            if (text.Length != 5) return 0;
            var hour = int.Parse(text.Substring(0, 2), CultureInfo.InvariantCulture);
            var minute = int.Parse(text.Substring(3, 2), CultureInfo.InvariantCulture);
            return hour * 60 + minute;
        }

        /// <summary>两位补零，菜谱/商品单价上限 99999 沿用 CS。</summary>
        public static bool IsValidMoney(decimal value, decimal min, decimal max) => value >= min && value <= max;

        public static decimal ToMoney(string value)
        {
            var text = Trim(value);
            if (text.Length == 0) return 0m;
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : 0m;
        }

        /// <summary>菜品/商品编号：≤ 20 位，不允许空白与控制字符。</summary>
        public static bool IsValidWareNo(string value)
        {
            var no = Trim(value);
            if (no.Length == 0 || no.Length > 20) return false;
            return no.All(c => !char.IsControl(c) && !char.IsWhiteSpace(c));
        }

        /// <summary>条码：≤ 100 位，仅数字与字母（文档 V716）。</summary>
        public static bool IsValidBarCode(string value)
        {
            var code = Trim(value);
            return code.Length <= 100 && code.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
        }

        /// <summary>每页行数上限：每日菜品单格 200 条（文档 V805）。</summary>
        public const int DishCellLimit = 200;
        public const int KeyValueLimit = 64;
    }

    /// <summary>
    /// 基础资料变更留痕（BS_ConsumeBasicLog）。粒度为“字段级一行”，
    /// 与业务写入同事务，不异步，保证可以回答“谁在什么时候把单价从 5 改成 8”。
    /// </summary>
    public static class ConsumeLog
    {
        public static void Write(
            SqlSession db,
            string tableName,
            string keyValue,
            string action,
            string fieldName,
            string before,
            string after,
            string userNo,
            string clientIp,
            string remark = null)
        {
            db.Exec(@"
    /* 现场旧表可能存在 Resource_Type NOT NULL 且无默认值，这里按现有行的取值写入 */
    DECLARE @hasRt bit = CASE WHEN COL_LENGTH('dbo.BS_ConsumeBasicLog','Resource_Type') IS NULL THEN 0 ELSE 1 END;
    DECLARE @rt nvarchar(100) = NULL;
    IF @hasRt = 1
    BEGIN
        SELECT TOP 1 @rt = CONVERT(nvarchar(100), Resource_Type)
        FROM dbo.BS_ConsumeBasicLog
        WHERE Resource_Type IS NOT NULL;
        IF @rt IS NULL
        BEGIN
            DECLARE @numericRt bit = 0;
            IF EXISTS (
                SELECT 1
                FROM sys.columns c
                JOIN sys.types t ON c.user_type_id = t.user_type_id
                WHERE c.object_id = OBJECT_ID('dbo.BS_ConsumeBasicLog')
                  AND c.name = 'Resource_Type'
                  AND t.name IN ('tinyint','smallint','int','bigint','bit','decimal','numeric','money','smallmoney','float','real'))
                SET @numericRt = 1;
            SET @rt = CASE WHEN @numericRt = 1 THEN N'0' ELSE N'' END;
        END
    END;

    IF @hasRt = 1
        INSERT INTO dbo.BS_ConsumeBasicLog (Resource_Type, Table_Name, Key_Value, Action_Type, Field_Name, Before_Value, After_Value, Operator, Client_Ip, Remark)
        VALUES (@rt, @table, @key, @action, @field, @before, @after, @user, @ip, @remark);
    ELSE
        INSERT INTO dbo.BS_ConsumeBasicLog (Table_Name, Key_Value, Action_Type, Field_Name, Before_Value, After_Value, Operator, Client_Ip, Remark)
        VALUES (@table, @key, @action, @field, @before, @after, @user, @ip, @remark);",
                SqlSession.P("@table", ConsumeRules.Cut(tableName, 50)),
                SqlSession.P("@key", ConsumeRules.Cut(keyValue, 100)),
                SqlSession.P("@action", action),
                SqlSession.P("@field", fieldName == null ? null : ConsumeRules.Cut(fieldName, 50)),
                SqlSession.P("@before", Trim(before)),
                SqlSession.P("@after", Trim(after)),
                SqlSession.P("@user", ConsumeRules.Cut(userNo, 20)),
                SqlSession.P("@ip", ConsumeRules.Cut(clientIp, 40)),
                SqlSession.P("@remark", remark == null ? null : ConsumeRules.Cut(remark, 200)));
        }

        /// <summary>批量操作只写一行汇总，避免日志量随行数膨胀（文档 14.6）。</summary>
        public static void WriteSummary(
            SqlSession db,
            string tableName,
            string keyValue,
            string action,
            string summary,
            string userNo,
            string clientIp)
        {
            Write(db, tableName, keyValue, action, null, null, summary, userNo, clientIp);
        }

        private static string Trim(string value)
        {
            if (value == null) return null;
            var text = value.Trim();
            if (text.Length <= 400) return text;
            return text.Substring(0, 400);
        }
    }

    /// <summary>
    /// 终端下发任务（BS_TerminalSyncTask / BS_TerminalSyncItem）。
    /// 状态机 0 待下发、1 下发中、2 成功、3 失败、4 取消、5 待人工（未配置通讯服务）。
    /// 任务状态由明细汇总得出，不独立推进。
    /// </summary>
    public static class ConsumeSync
    {
        public const string TypeTerminal = "TERMINAL";
        public const string TypeWare = "WARE";
        public const string TypeDish = "DISH";
        public const string TypeDiscount = "DISCOUNT";
        public const string TypeKeyValue = "KEYVALUE";
        public const string TypeMocMode = "MOCMODE";

        /// <summary>按食堂或子系统取目标终端；未配置通讯服务时明细直接落 5 待人工。</summary>
        public static List<string> TargetMocs(SqlSession db, string areaNo, string systemNo = "SF")
        {
            var sql = "SELECT MOC_No FROM dbo.ST_MOC WHERE System_No = @sys";
            var parameters = new List<SqlParameter> { SqlSession.P("@sys", systemNo) };
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                sql += " AND Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }
            sql += " ORDER BY MOC_No";
            return db.Query<ConsumeCodeRow>(sql, parameters.ToArray()).Select(r => r.code ?? string.Empty)
                .Where(code => code.Length > 0).ToList();
        }

        /// <summary>
        /// 建一条下发任务与逐台明细。资料保存成功后再调用，下发失败不回滚资料（文档 3.5）。
        /// </summary>
        public static string CreateTask(
            SqlSession db,
            string syncType,
            string sourceTable,
            string sourceKey,
            IReadOnlyCollection<string> mocNos,
            string userNo,
            string remark,
            bool immediate = false)
        {
            var taskNo = "TS" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                         + ConsumeRules.RandomSeed.Next(100, 1000).ToString(CultureInfo.InvariantCulture);
            var hasService = HasSyncService(db);
            // immediate=true 表示由 BS 自己执行（终端参数下发复用 ConsumeAndSvr 的 PushParam），
            // 不再依赖外部 Sync.Service.Url；资料变更自动生成的任务仍保持“待人工”。
            var initialStatus = hasService || immediate ? (byte)0 : (byte)5;

            db.Exec(@"
    INSERT INTO dbo.BS_TerminalSyncTask (Task_No, Sync_Type, Source_Table, Source_Key, Moc_Total, Success_Count, Fail_Count, Status, Create_User, Remark)
    VALUES (@task, @type, @table, @key, @total, 0, 0, 0, @user, @remark)",
                SqlSession.P("@task", taskNo),
                SqlSession.P("@type", ConsumeRules.Cut(syncType, 20)),
                SqlSession.P("@table", sourceTable == null ? null : ConsumeRules.Cut(sourceTable, 50)),
                SqlSession.P("@key", sourceKey == null ? null : ConsumeRules.Cut(sourceKey, 100)),
                SqlSession.P("@total", mocNos.Count),
                SqlSession.P("@user", ConsumeRules.Cut(userNo, 20)),
                SqlSession.P("@remark", remark == null ? null : ConsumeRules.Cut(remark, 200)));

            foreach (var mocNo in mocNos)
            {
                db.Exec(@"
    INSERT INTO dbo.BS_TerminalSyncItem (Task_No, MOC_No, Status, Retry_Count)
    VALUES (@task, @moc, @status, 0)",
                    SqlSession.P("@task", taskNo),
                    SqlSession.P("@moc", ConsumeRules.Cut(mocNo, 6)),
                    SqlSession.P("@status", initialStatus));
            }

            if (mocNos.Count > 0 && !hasService && !immediate)
            {
                db.Exec("UPDATE dbo.BS_TerminalSyncTask SET Status = 5, Remark = ISNULL(Remark, '') + N'（未配置硬件通讯服务，待人工下发）' WHERE Task_No = @task",
                    SqlSession.P("@task", taskNo));
            }

            return taskNo;
        }

        /// <summary>通讯服务地址取系统参数 Sync.Service.Url；未配置时任务置 5 待人工，不抛错。</summary>
        private static bool HasSyncService(SqlSession db)
        {
            var value = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Sync.Service.Url'") as string;
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    /// <summary>
    /// TERMINAL 类型下发任务的执行器。端机状态页的“下传参数”和终端机设置页的“下发”共用一个指令
    /// （MocCommand.Send("PushParam")），区别只在台账：这里把逐台结果写回 BS_TerminalSyncItem。
    /// 其他类型（商品/菜品/餐别模式）仍交给外部 Sync.Service.Url，保持待人工语义。
    /// </summary>
    public static class ConsumeSyncExecutor
    {
        public static void Start(string taskNo)
        {
            var no = ConsumeRules.Trim(taskNo);
            Task.Run(() =>
            {
                try
                {
                    using (var db = SqlAccess.Open())
                    {
                        Run(db, no);
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        using (var db = SqlAccess.Open())
                        {
                            db.Exec(@"UPDATE dbo.BS_TerminalSyncTask
                                         SET Status = 3, Finish_Time = GETDATE(),
                                             Remark = ISNULL(Remark, '') + N'；下发执行异常：' + @msg
                                       WHERE Task_No = @no",
                                SqlSession.P("@msg", ConsumeRules.Cut(ex.Message, 160)),
                                SqlSession.P("@no", no));
                        }
                    }
                    catch
                    {
                        // 数据库不可用时无计可施，仅防止后台线程崩溃
                    }
                }
            });
        }

        public static void Run(SqlSession db, string taskNo)
        {
            var no = ConsumeRules.Trim(taskNo);
            var syncType = db.Scalar("SELECT Sync_Type FROM dbo.BS_TerminalSyncTask WHERE Task_No = @no",
                SqlSession.P("@no", no)) as string;
            if (!string.Equals(syncType, ConsumeSync.TypeTerminal, StringComparison.OrdinalIgnoreCase)) return;

            var items = db.Query<SyncItemLite>(@"
    SELECT i.Item_ID AS itemId, i.MOC_No AS mocNo, i.Status AS status
      FROM dbo.BS_TerminalSyncItem i
     WHERE i.Task_No = @no AND i.Status IN (0, 1)
     ORDER BY i.Item_ID", SqlSession.P("@no", no));
            if (items.Count == 0) return;

            db.Exec(@"UPDATE dbo.BS_TerminalSyncTask
                         SET Status = 1, Start_Time = GETDATE(), Finish_Time = NULL
                       WHERE Task_No = @no", SqlSession.P("@no", no));

            var mapJson = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.ActionMap'") as string;
            var okCount = 0;
            var failCount = 0;
            var problems = new List<string>();

            foreach (var item in items)
            {
                var mocNo = ConsumeRules.Trim(item.mocNo);
                db.Exec(@"UPDATE dbo.BS_TerminalSyncItem
                             SET Status = 1, Start_Time = GETDATE(), Finish_Time = NULL,
                                 Cost_Ms = NULL, Error_Code = NULL, Error_Msg = NULL
                           WHERE Item_ID = @id", SqlSession.P("@id", item.itemId));

                var stopwatch = Stopwatch.StartNew();
                string error = null;
                try
                {
                    var busy = db.Scalar("SELECT TOP 1 Comm_Content FROM dbo.ST_MOC WHERE MOC_No = @no",
                        SqlSession.P("@no", mocNo)) as string;
                    var address = MocService.Resolve(db, mocNo, out var addressError);
                    var commStatus = db.ScalarInt("SELECT ISNULL(CONVERT(int, Comm_Status), 0) FROM dbo.ST_MOC WHERE MOC_No = @no",
                        SqlSession.P("@no", mocNo));

                    if (MocJob.IsBusy(busy))
                    {
                        error = "该终端正在被 CS 端或其他请求操作，请稍后重试";
                    }
                    else if (address == null)
                    {
                        error = addressError ?? "无法确定消费服务地址";
                    }
                    else if (commStatus != 1)
                    {
                        // 收集端(noReply)通道只发不收、拿不到执行回执，但仍以 Comm_Status 判联机：
                        // 脱机终端即使命令投递到收集服务也到不了终端，不能记成下发成功。
                        error = "终端当前为脱机状态，请联机后再下发";
                    }
                    else
                    {
                        var locked = MocLock.Acquire(db, mocNo);
                        if (locked == 0)
                        {
                            error = "该终端有进行中的下发作业，请等待完成后再试";
                        }
                        else
                        {
                            try
                            {
                                var result = MocCommand.Send(address, "PushParam", mocNo, false, mapJson, "MocState");
                                if (!result.ok) error = result.message;
                            }
                            finally
                            {
                                MocLock.Release(db, mocNo);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                stopwatch.Stop();

                if (error == null) okCount++;
                else
                {
                    failCount++;
                    problems.Add(mocNo + "：" + error);
                }

                db.Exec(@"UPDATE dbo.BS_TerminalSyncItem
                             SET Status = @status, Finish_Time = GETDATE(), Cost_Ms = @ms,
                                 Error_Code = @code, Error_Msg = @msg
                           WHERE Item_ID = @id",
                    SqlSession.P("@status", (byte)(error == null ? 2 : 3)),
                    SqlSession.P("@ms", (int)stopwatch.ElapsedMilliseconds),
                    SqlSession.P("@code", error == null ? null : "EXEC"),
                    SqlSession.P("@msg", ConsumeRules.Cut(error, 400)),
                    SqlSession.P("@id", item.itemId));
            }

            var taskStatus = failCount == 0 ? 2 : 3;
            var detail = ConsumeRules.Cut(string.Join("；", problems), 160);
            db.Exec(@"UPDATE dbo.BS_TerminalSyncTask
                         SET Status = @status, Success_Count = @ok, Fail_Count = @fail,
                             Finish_Time = GETDATE(),
                             Remark = CASE WHEN @detail = '' THEN Remark
                                           ELSE ISNULL(Remark, '') + N'；' + @detail END
                       WHERE Task_No = @no",
                SqlSession.P("@status", (byte)taskStatus),
                SqlSession.P("@ok", okCount),
                SqlSession.P("@fail", failCount),
                SqlSession.P("@detail", detail),
                SqlSession.P("@no", no));
        }

        private sealed class SyncItemLite
        {
            public long itemId { get; set; }
            public string mocNo { get; set; }
            public int status { get; set; }
        }
    }

    /// <summary>
    /// 「下发状态」/「下发结果」两列的统一口径：合并两处下发台账，按终端取最近一次真实下发。
    /// 端机状态页的下传参数/名单/收集写 BS_MaintJob(mocstate)，终端设置页的下发写
    /// BS_TerminalSyncTask(TERMINAL)，过去两页各读一张表导致同一台终端显示不一致。
    /// 这里 UNION ALL 后按有效时间（完成→开始→建单）倒序取 TOP 1，两页共用同一片段。
    /// 依赖外层表别名 m（dbo.ST_MOC m）；SQL 2008 R2 兼容，不用 TRY_CAST / STRING_AGG。
    /// </summary>
    public static class BsConsumeLastDownload
    {
        public const string UnionSql = @"
      SELECT i.Status AS lastStatus, N'下发终端参数' AS lastName,
             ISNULL(i.Error_Msg, N'') AS lastMessage,
             ISNULL(i.Finish_Time, ISNULL(i.Start_Time, t.Create_Time)) AS lastTime,
             i.Task_No AS lastTaskNo, CONVERT(bigint, i.Item_ID) AS sortId, 1 AS sortRank
        FROM dbo.BS_TerminalSyncItem i
        JOIN dbo.BS_TerminalSyncTask t ON t.Task_No = i.Task_No AND t.Sync_Type = 'TERMINAL'
       WHERE i.MOC_No = m.MOC_No
      UNION ALL
      SELECT i.Status AS lastStatus, ISNULL(j.Job_Name, N'终端作业') AS lastName,
             ISNULL(i.Message, N'') AS lastMessage,
             ISNULL(i.Finish_Time, ISNULL(i.Start_Time, j.Create_Time)) AS lastTime,
             N'JOB' + CONVERT(varchar(20), j.Job_ID) AS lastTaskNo,
             CONVERT(bigint, i.Item_ID) AS sortId, 0 AS sortRank
        FROM dbo.BS_MaintJobItem i
        JOIN dbo.BS_MaintJob j ON j.Job_ID = i.Job_ID AND j.Job_Type = 'mocstate'
       WHERE i.MOC_No = m.MOC_No";

        public const string OrderSql = " ORDER BY u.lastTime DESC, u.sortRank DESC, u.sortId DESC";

        public const string ApplySql = @"
  OUTER APPLY (
      SELECT TOP 1 u.lastStatus, u.lastName, u.lastMessage, u.lastTime, u.lastTaskNo
        FROM (" + UnionSql + @") u" + OrderSql + @"
  ) ld";

        public const string StatusScalar = @"ISNULL((SELECT TOP 1 u.lastStatus FROM (" + UnionSql + @") u" + OrderSql + @"), 0)";
    }

    public class ConsumeCodeRow
    {
        public string code { get; set; }
        public string name { get; set; }
        public int cnt { get; set; }
    }

    /// <summary>
    /// 引用检查：删除前的“可删性”判定。每个方法返回引用摘要，空集合表示可删。
    /// 检查与删除必须在同一事务内，避免检查与删除之间被插入新引用（文档 4.6）。
    /// </summary>
    public static class ConsumeRef
    {
        public static List<string> SectionAreas(SqlSession db, string sectNo)
        {
            return db.Query<ConsumeCodeRow>(
                    "SELECT Area_No AS code, Area_Name AS name FROM dbo.XF_Area WHERE Sect_No = @no ORDER BY Area_No",
                    SqlSession.P("@no", sectNo))
                .Select(r => (r.code ?? string.Empty) + " " + (r.name ?? string.Empty)).ToList();
        }

        public static List<string> AreaMocs(SqlSession db, string areaNo)
        {
            return db.Query<ConsumeCodeRow>(
                    "SELECT MOC_No AS code, MOC_Name AS name FROM dbo.ST_MOC WHERE Area_No = @no ORDER BY MOC_No",
                    SqlSession.P("@no", areaNo))
                .Select(r => (r.code ?? string.Empty) + " " + (r.name ?? string.Empty)).ToList();
        }

        public static List<string> RepastRefs(SqlSession db, string repastNo)
        {
            var result = new List<string>();
            var dish = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInWeek WHERE Repast_No = @no", SqlSession.P("@no", repastNo));
            if (dish > 0) result.Add($"每日菜品排布 {dish} 条");
            var mode = db.ScalarInt("SELECT COUNT(1) FROM dbo.SF_MocConsumeMode WHERE Repast_No = @no", SqlSession.P("@no", repastNo));
            if (mode > 0) result.Add($"终端餐别模式 {mode} 条");
            var consume = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume WHERE Repast_No = @no", SqlSession.P("@no", repastNo));
            if (consume > 0) result.Add($"消费流水 {consume} 条");
            return result;
        }

        public static List<string> RepastUsage(SqlSession db, string repastNo)
        {
            var dish = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInWeek WHERE Repast_No = @no", SqlSession.P("@no", repastNo));
            return dish > 0 ? new List<string> { $"每日菜品排布 {dish} 条" } : new List<string>();
        }

        public static List<string> WareTypeRefs(SqlSession db, string typeNo, string systemNo)
        {
            var count = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE Ware_Type = @no AND System_No = @sys",
                SqlSession.P("@no", typeNo), SqlSession.P("@sys", systemNo));
            return count > 0 ? new List<string> { $"{(systemNo == "SF" ? "菜谱" : "商品")} {count} 条" } : new List<string>();
        }

        public static List<string> WareRefs(SqlSession db, int wareId, string systemNo)
        {
            var result = new List<string>();
            var consume = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
            if (consume > 0) result.Add($"消费流水 {consume} 条");
            var detail = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_ConsumeDetail WHERE ware_id = @id", SqlSession.P("@id", wareId));
            if (detail > 0) result.Add($"消费明细 {detail} 条");
            return result;
        }

        public static int DishRefs(SqlSession db, int wareId)
        {
            return db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInWeek WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
        }

        public static List<string> DiscountRefs(SqlSession db, int kind)
        {
            var count = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind));
            return count > 0 ? new List<string> { $"终端 {count} 台" } : new List<string>();
        }

        public static List<string> KeyTypeRefs(SqlSession db, int keyType)
        {
            var count = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_MOC WHERE Key_Type = @key", SqlSession.P("@key", keyType));
            return count > 0 ? new List<string> { $"终端 {count} 台" } : new List<string>();
        }

        public static List<string> MocRefs(SqlSession db, string mocNo)
        {
            var result = new List<string>();
            var consume = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume WHERE MOC_No = @no", SqlSession.P("@no", mocNo));
            if (consume > 0) result.Add($"消费流水 {consume} 条");
            var detail = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_ConsumeDetail WHERE moc_no = @no", SqlSession.P("@no", mocNo));
            if (detail > 0) result.Add($"消费明细 {detail} 条");
            var mode = db.ScalarInt("SELECT COUNT(1) FROM dbo.SF_MocConsumeMode WHERE Moc_No = @no", SqlSession.P("@no", mocNo));
            if (mode > 0) result.Add($"餐别模式 {mode} 条");
            var sync = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_TerminalSyncItem WHERE MOC_No = @no", SqlSession.P("@no", mocNo));
            if (sync > 0) result.Add($"下发明细 {sync} 条");
            return result;
        }
    }

    /// <summary>
    /// 拼音码：CS 用 ChnToPY 生成 Ware_PY 供检索。BS 端不重写这套算法，
    /// 改为在库里建一个同名函数（update.sql 第十四章的 BS_ChnToPY），
    /// 由 SQL 按 Chinese_PRC 排序规则取首字母；函数缺失时表达式退化为 NULL，
    /// 保证脚本没跑也不会写坏资料。
    /// </summary>
    public static class ConsumePy
    {
        public static string Expression(SqlSession db, string paramName = "@name")
        {
            var exists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_ChnToPY', 'FN') IS NULL THEN 0 ELSE 1 END") > 0;
            return exists ? "dbo.BS_ChnToPY(" + paramName + ")" : "NULL";
        }
    }

    /// <summary>图片内容类型嗅探：只按文件头判断，不信任客户端声明的 Content-Type。</summary>
    public static class ConsumeImage
    {
        public const int MaxBytes = 2 * 1024 * 1024;

        public static string ContentType(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8) return "image/jpeg";
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
            if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D) return "image/bmp";
            if (bytes.Length >= 4 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return "image/gif";
            return "application/octet-stream";
        }
    }

    /// <summary>
    /// 终端并发锁（BS_MocExt.Sync_Lock）的统一入口。
    /// 关键：CS 新建的终端在 ST_MOC 有记录、但 BS_MocExt 往往还没有对应扩展行（本库 8 台里有 7 台缺）。
    /// 旧代码直接 UPDATE ... WHERE ISNULL(Sync_Lock,0)=0，行不存在时影响行数也是 0，
    /// 于是把“没有锁记录”误判成“有进行中的下发作业”，导致该终端的所有下发动作永远失败。
    /// 这里用一条语句先按主键补行（Sync_Lock 默认 0）再抢锁，返回值与旧调用方语义一致：1 拿到锁、0 被占用。
    /// </summary>
    public static class MocLock
    {
        public static int Acquire(SqlSession db, string mocNo)
        {
            var no = ConsumeRules.Trim(mocNo);
            return db.ScalarInt(@"DECLARE @got int = 0;
UPDATE dbo.BS_MocExt SET Sync_Lock = 1 WHERE MOC_No = @no AND ISNULL(Sync_Lock, 0) = 0;
SET @got = @@ROWCOUNT;
IF @got = 0
BEGIN
    BEGIN TRY
        INSERT INTO dbo.BS_MocExt (MOC_No, Is_Enabled, Online_Status, Sync_Policy, Sync_Lock, Update_User, Update_Time)
        SELECT @no, 1, 0, 0, 1, 'SYSTEM', GETDATE()
         WHERE EXISTS (SELECT 1 FROM dbo.ST_MOC WHERE MOC_No = @no)
           AND NOT EXISTS (SELECT 1 FROM dbo.BS_MocExt WHERE MOC_No = @no);
        SET @got = @@ROWCOUNT;
    END TRY
    BEGIN CATCH
        SET @got = 0;
    END CATCH
END
SELECT @got;", SqlSession.P("@no", no));
        }

        public static void Release(SqlSession db, string mocNo)
        {
            db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock = 0 WHERE MOC_No = @no",
                SqlSession.P("@no", ConsumeRules.Trim(mocNo)));
        }
    }
}
