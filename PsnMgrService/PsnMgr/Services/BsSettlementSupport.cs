using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgr.Bs
{
    /// <summary>结算执行记录（BS_SettleRun），一条截止日期 × 一种执行方式一条，可回填。</summary>
    public sealed class SettleRunRow
    {
        public int Run_ID { get; set; }
        public DateTime? Settle_Date { get; set; }
        public DateTime? From_Date { get; set; }
        public DateTime? To_Date { get; set; }
        public string Run_Mode { get; set; }
        public byte Status { get; set; }
        public int? Person_Count { get; set; }
        public decimal? Supply_Total { get; set; }
        public decimal? Consume_Total { get; set; }
        public int? Job_ID { get; set; }
        public string Message { get; set; }
        public string Create_User { get; set; }
        public DateTime? Create_Time { get; set; }
        public DateTime? Finish_Time { get; set; }
    }

    /// <summary>
    /// 财务结算留痕。BS 不做结算计算（口径在 CS 的 uFinancialSettle），
    /// 只负责参数校验、建单、门禁、回填与对账，全部落在 BS_SettleRun。
    /// ST_Settle 由 CS 维护且安装脚本里没有定义，这里一律先判存在再读。
    /// </summary>
    public static class SettlementStore
    {
        public const string ModeCs = "CS";
        public const string ModeManual = "MANUAL";

        private const string RunSelect = @"SELECT Run_ID, Settle_Date, From_Date, To_Date, Run_Mode, Status,
                   Person_Count, Supply_Total, Consume_Total, Job_ID, Message, Create_User, Create_Time, Finish_Time
              FROM dbo.BS_SettleRun";

        /// <summary>ST_Settle 是否存在。缺失时按“首次结算”处理，不抛错。</summary>
        public static bool SettleTableExists(SqlSession db)
        {
            return db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.ST_Settle', 'U') IS NULL THEN 0 ELSE 1 END") == 1;
        }

        /// <summary>上次结算日期：ST_Settle 的最大日期与 BS_SettleRun 的成功记录取较大者。</summary>
        public static DateTime? LastSettleDate(SqlSession db)
        {
            DateTime? last = null;
            if (SettleTableExists(db))
            {
                // ST_Settle 结构随 CS 版本变化，只按 S_Date 取最大值，不引用其它列。
                var hasDate = db.ScalarInt(
                    "SELECT CASE WHEN COL_LENGTH('dbo.ST_Settle', 'S_Date') IS NULL THEN 0 ELSE 1 END") == 1;
                if (hasDate)
                {
                    var raw = db.Scalar("SELECT MAX(S_Date) FROM dbo.ST_Settle");
                    var parsed = ParseDate(raw);
                    if (parsed.HasValue) last = parsed;
                }
            }

            if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_SettleRun', 'U') IS NULL THEN 0 ELSE 1 END") == 1)
            {
                var raw = db.Scalar("SELECT MAX(Settle_Date) FROM dbo.BS_SettleRun WHERE Status = 2");
                var parsed = ParseDate(raw);
                if (parsed.HasValue && (!last.HasValue || parsed.Value > last.Value)) last = parsed;
            }

            return last;
        }

        /// <summary>同一截止日期是否已存在结算记录（任意状态，防止重复建单）。</summary>
        public static SettleRunRow FindRun(SqlSession db, DateTime settleDate)
        {
            return db.QuerySingle<SettleRunRow>(
                RunSelect + @" WHERE CAST(Settle_Date AS DATE) = @d ORDER BY Run_ID DESC",
                SqlSession.P("@d", settleDate.Date));
        }

        public static int CreateRun(SqlSession db, DateTime settleDate, DateTime from, DateTime to,
            string mode, string user, int? jobId)
        {
            db.Exec(
                @"INSERT INTO dbo.BS_SettleRun (Settle_Date, From_Date, To_Date, Run_Mode, Status, Job_ID,
                                               Message, Create_User, Create_Time)
                  VALUES (@d, @from, @to, @mode, 1, @job, N'待 CS 执行', @user, GETDATE())",
                SqlSession.P("@d", settleDate.Date), SqlSession.P("@from", from), SqlSession.P("@to", to),
                SqlSession.P("@mode", mode), SqlSession.P("@job", (object)jobId ?? DBNull.Value),
                SqlSession.P("@user", user));
            return Convert.ToInt32(db.Scalar(
                "SELECT MAX(Run_ID) FROM dbo.BS_SettleRun WHERE CAST(Settle_Date AS DATE) = @d",
                SqlSession.P("@d", settleDate.Date)));
        }

        /// <summary>回填：只写 BS_SettleRun，不动 ST_PersonAccount（计算由 CS 完成）。</summary>
        public static void Backfill(SqlSession db, int runId, int personCount, decimal supply, decimal consume,
            string message)
        {
            db.Exec(
                @"UPDATE dbo.BS_SettleRun
                     SET Status = 2, Person_Count = @pc, Supply_Total = @supply, Consume_Total = @consume,
                         Message = @msg, Finish_Time = GETDATE()
                   WHERE Run_ID = @id",
                SqlSession.P("@pc", personCount), SqlSession.P("@supply", supply), SqlSession.P("@consume", consume),
                SqlSession.P("@msg", message), SqlSession.P("@id", runId));
        }

        public static void MarkFailed(SqlSession db, int runId, string message)
        {
            db.Exec(
                "UPDATE dbo.BS_SettleRun SET Status = 3, Message = @msg, Finish_Time = GETDATE() WHERE Run_ID = @id",
                SqlSession.P("@msg", message), SqlSession.P("@id", runId));
        }

        public static List<SettleRunRow> List(SqlSession db, int page, int pageSize, out int total)
        {
            var all = db.Query<SettleRunRow>(RunSelect + " ORDER BY Settle_Date DESC, Run_ID DESC");
            total = all.Count;
            return all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        }

        private static DateTime? ParseDate(object raw)
        {
            if (raw == null) return null;
            var text = Convert.ToString(raw, CultureInfo.InvariantCulture);
            DateTime value;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return null;
            return value.Date;
        }
    }
}
