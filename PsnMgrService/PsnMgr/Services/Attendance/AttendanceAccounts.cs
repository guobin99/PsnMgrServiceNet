using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>账套管理：列表/详情/新建/结转/转入/删除/操作记录。结转与转入按表独立事务提交，支持断点续做。</summary>
    public static class AttendanceAccounts
    {
        private const string LockAccountOp = "KQ.AccountOp";

        private class TransferTable
        {
            public string TableName { get; set; }
            public string DateField { get; set; }
            public int TransferIndex { get; set; }
            public int DeleteIndex { get; set; }
        }

        private class AccountRow
        {
            public int IdKey { get; set; }
            public string AccountCode { get; set; }
            public string AccountName { get; set; }
            public DateTime? AccountDate { get; set; }
            public string DateBgn { get; set; }
            public string DateEnd { get; set; }
            public int AccountFlag { get; set; }
            public string Remark { get; set; }
            public string UserNo { get; set; }
            public DateTime? UpdateDate { get; set; }
        }

        private class OpRow
        {
            public long IdKey { get; set; }
            public string AccountCode { get; set; }
            public int OpType { get; set; }
            public int Step { get; set; }
            public string TableName { get; set; }
            public int? RowCount { get; set; }
            public int Result { get; set; }
            public string Operator { get; set; }
            public DateTime OpTime { get; set; }
            public string Message { get; set; }
        }

        private static List<TransferTable> LoadTransferTables(SqlSession db, string orderBy)
        {
            var order = string.Equals(orderBy, "delete", StringComparison.OrdinalIgnoreCase) ? "Delete_Index" : "Transfer_Index";
            var rows = db.QueryRows("SELECT Table_Name, Date_Field, Transfer_Index, Delete_Index FROM dbo.KQ_TransferTables ORDER BY " + order);
            return rows.Select(r => new TransferTable
            {
                TableName = Att.Str(r["Table_Name"]),
                DateField = Att.Str(r["Date_Field"]),
                TransferIndex = Att.Int(r["Transfer_Index"]),
                DeleteIndex = Att.Int(r["Delete_Index"]),
            }).Where(t => Regex.IsMatch(t.TableName, "^[A-Za-z0-9_]+$") && Regex.IsMatch(t.DateField, "^[A-Za-z0-9_]+$")).ToList();
        }

        private static List<AccountRow> LoadAccounts(SqlSession db)
        {
            return db.QueryRows(@"SELECT ID_KEY, Account_Code, Account_Name, Account_Date, Date_Bgn, Date_End, Account_Flag, Remark, User_No, Update_Date
FROM dbo.KQ_Account ORDER BY ID_KEY").Select(r => new AccountRow
            {
                IdKey = Att.Int(r["ID_KEY"]),
                AccountCode = Att.Str(r["Account_Code"]),
                AccountName = Att.Str(r["Account_Name"]),
                AccountDate = r["Account_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Account_Date"]),
                DateBgn = Att.Str(r["Date_Bgn"]),
                DateEnd = Att.Str(r["Date_End"]),
                AccountFlag = Att.Int(r["Account_Flag"]),
                Remark = Att.Str(r["Remark"]),
                UserNo = Att.Str(r["User_No"]),
                UpdateDate = r["Update_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Update_Date"]),
            }).ToList();
        }

        private static object ToDto(AccountRow a, bool includeOps = false, List<OpRow> ops = null)
        {
            var dto = new Dictionary<string, object>();
            dto["idKey"] = a.IdKey;
            dto["accountCode"] = a.AccountCode;
            dto["accountName"] = a.AccountName;
            dto["accountDate"] = a.AccountDate.HasValue ? a.AccountDate.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
            dto["dateBgn"] = string.IsNullOrEmpty(a.DateBgn) ? null : a.DateBgn;
            dto["dateEnd"] = a.AccountFlag == 0 || string.IsNullOrEmpty(a.DateEnd) ? null : a.DateEnd;
            dto["accountFlag"] = a.AccountFlag;
            dto["flagText"] = Att.FlagText(a.AccountFlag);
            dto["status"] = a.AccountFlag == 0 ? "current" : a.AccountFlag == 1 ? "closed" : "carriedIn";
            dto["remark"] = a.Remark;
            dto["userNo"] = a.UserNo;
            dto["updateDate"] = a.UpdateDate.HasValue ? a.UpdateDate.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
            if (includeOps) dto["ops"] = (ops ?? new List<OpRow>()).Select(ToOpDto).ToList();
            return dto;
        }

        private static object ToOpDto(OpRow o)
        {
            var typeText = o.OpType == 1 ? "新建" : o.OpType == 2 ? "结转" : o.OpType == 3 ? "转入" : o.OpType == 4 ? "删除" : o.OpType == 5 ? "结转续做" : o.OpType == 6 ? "转入续做" : "操作";
            return new
            {
                idKey = o.IdKey,
                accountCode = o.AccountCode,
                opType = o.OpType,
                opTypeText = typeText,
                step = o.Step,
                tableName = o.TableName,
                rowCount = o.RowCount ?? 0,
                result = o.Result,
                resultText = o.Result == 0 ? "成功" : o.Result == 1 ? "失败" : "进行中",
                @operator = o.Operator,
                opTime = o.OpTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                message = o.Message,
            };
        }

        private static OpRow ReadOp(SqlSession db, long idKey)
        {
            var r = db.QuerySingleRow(@"SELECT ID_KEY, Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message FROM dbo.BS_KqAccountOp WHERE ID_KEY=@id", SqlSession.P("@id", idKey));
            return r == null ? null : MapOp(r);
        }

        private static OpRow MapOp(Dictionary<string, object> r)
        {
            return new OpRow
            {
                IdKey = Convert.ToInt64(r["ID_KEY"], CultureInfo.InvariantCulture),
                AccountCode = Att.Str(r["Account_Code"]),
                OpType = Att.Int(r["Op_Type"]),
                Step = Att.Int(r["Step"]),
                TableName = Att.Str(r["Table_Name"]),
                RowCount = Att.NInt(r["Row_Count"]),
                Result = Att.Int(r["Result"]),
                Operator = Att.Str(r["Operator"]),
                OpTime = r["Op_Time"] == null ? DateTime.Now : Convert.ToDateTime(r["Op_Time"]),
                Message = Att.Str(r["Message"]),
            };
        }

        public static AttResult List(string currentAccountCode)
        {
            using (var db = SqlAccess.Open())
            {
                var accounts = LoadAccounts(db);
                var items = accounts.Select(a => ToDto(a)).ToList();
                var active = accounts.FirstOrDefault(a => a.AccountFlag == 0);
                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2");
                return AttResult.Success(new
                {
                    items = items,
                    total = items.Count,
                    currentAccountCode = active == null ? null : active.AccountCode,
                    selectedAccountCode = string.IsNullOrWhiteSpace(currentAccountCode) ? null : currentAccountCode.Trim(),
                    hasActiveAccount = active != null,
                    hasCarriedInAccount = accounts.Any(a => a.AccountFlag == 2),
                    inProgress = running,
                    activeCount = accounts.Count(a => a.AccountFlag == 0),
                });
            }
        }

        public static AttResult Detail(string code, string currentAccountCode)
        {
            using (var db = SqlAccess.Open())
            {
                code = (code ?? string.Empty).Trim();
                var accounts = LoadAccounts(db);
                var account = accounts.FirstOrDefault(a => string.Equals(a.AccountCode, code, StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                var ops = db.QueryRows(@"SELECT TOP 20 ID_KEY, Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message
FROM dbo.BS_KqAccountOp WHERE Account_Code=@c ORDER BY ID_KEY DESC", SqlSession.P("@c", account.AccountCode)).Select(MapOp).ToList();
                var tables = LoadTransferTables(db, "transfer");
                return AttResult.Success(new
                {
                    account = ToDto(account, true, ops),
                    transferTables = tables.Select(t => new { tableName = t.TableName, dateField = t.DateField, transferIndex = t.TransferIndex, deleteIndex = t.DeleteIndex }).ToList(),
                    isCurrentSelected = string.Equals(code, currentAccountCode ?? string.Empty, StringComparison.OrdinalIgnoreCase),
                    carriedInCount = accounts.Count(a => a.AccountFlag == 2),
                });
            }
        }

        public static AttResult Create(AttAccountCreateRequest request, string userNo)
        {
            if (request == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var today = DateTime.Today;
                var code = Att.Trim(request.AccountCode);
                if (code.Length == 0) code = today.ToString("yyyyMM", CultureInfo.InvariantCulture);
                code = code.ToUpperInvariant();
                var name = Att.Trim(request.AccountName);
                if (name.Length == 0) name = today.Year.ToString(CultureInfo.InvariantCulture) + "年" + today.Month.ToString(CultureInfo.InvariantCulture) + "月账套";
                var bgnText = Att.Trim(request.DateBgn);
                if (bgnText.Length == 0) bgnText = new DateTime(today.Year, today.Month, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (!Regex.IsMatch(code, "^[0-9]{1,10}$")) return AttResult.Fail(400, "40001", "账套代号必填，仅允许数字，最长 10 位");
                if (Att.DbLen(name) > 40) return AttResult.Fail(400, "40001", "账套名称不能为空且长度不能超过 40 字节（约 20 个汉字）");
                DateTime bgn;
                if (!Att.IsDate(bgnText, out bgn)) return AttResult.Fail(400, "40001", "启用日期格式应为 yyyy-MM-dd");
                if (bgn > today) return AttResult.Fail(400, "40002", "启用日期不得晚于当前日期");

                var active = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Flag=0");
                if (active > 0) return AttResult.Fail(409, Att.CodeAccountState, "已存在未结转账套，请先办理结转后再新建账套");

                db.Begin();
                try
                {
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c", SqlSession.P("@c", code)) > 0)
                    {
                        db.Rollback();
                        return AttResult.Fail(409, Att.CodeAccountDuplicate, "账套代号[" + code + "]已存在（含已结转与被转入账套），请更换代号");
                    }
                    db.Exec(@"INSERT INTO dbo.KQ_Account(Account_Code, Account_Name, Account_Date, Date_Bgn, Date_End, Account_Flag, Remark, User_No, Update_Date)
VALUES (@c, @n, GETDATE(), @b, NULL, 0, @r, @u, GETDATE())",
                        SqlSession.P("@c", code), SqlSession.P("@n", name), SqlSession.P("@b", bgnText),
                        SqlSession.P("@r", Att.Cut(Att.Trim(request.Remark), 100)), SqlSession.P("@u", Att.Cut(userNo, 20)));
                    db.Exec(@"INSERT INTO dbo.BS_KqAccountOp(Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message)
VALUES (@c, 1, 0, 'KQ_Account', 1, 0, @u, GETDATE(), @m)",
                        SqlSession.P("@c", code), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@m", "新建账套：" + name));
                    Att.Audit(db, userNo, "account", "create", "KQ_Account", code, null, name, "新建账套，启用日期 " + bgnText);
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    if (ex.Message.IndexOf("UQ", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("UNIQUE", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("PRIMARY", StringComparison.OrdinalIgnoreCase) >= 0)
                        return AttResult.Fail(409, Att.CodeAccountDuplicate, "账套代号[" + code + "]已存在，请更换代号");
                    throw;
                }
                var created = LoadAccounts(db).FirstOrDefault(a => a.AccountCode == code);
                return AttResult.Success(ToDto(created ?? new AccountRow { AccountCode = code, AccountName = name, DateBgn = bgnText, AccountFlag = 0 }));
            }
        }

        /* ==================== 结转 / 转入 共用 ==================== */

        private static string ScalarDateRangeBgn(string dateBgn, DateTime dateEnd, string tableName)
        {
            DateTime bgn;
            if (!Att.IsDate(dateBgn, out bgn)) bgn = dateEnd;
            if (IsMinusOneDayTable(tableName)) bgn = bgn.AddDays(-1);
            return Att.DateText(bgn);
        }

        private static bool IsAccountCodeTable(string dateField)
        {
            return string.Equals(dateField, "Account_Code", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMinusOneDayTable(string tableName)
        {
            return string.Equals(tableName, "KQ_Download", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tableName, "KQ_SupplyTime", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>结转/转入范围：原始刷卡与补卡数据按 CS 口径少转出一天（DateEnd 当天保留）。</summary>
        private static void ResolveRange(string tableName, string dateField, string dateBgn, string dateEnd, out string rangeBgn, out string rangeEnd)
        {
            DateTime b, e;
            DateTime.TryParseExact(dateBgn ?? string.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out b);
            DateTime.TryParseExact(dateEnd ?? string.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out e);
            if (e == DateTime.MinValue) e = b;
            if (IsMinusOneDayTable(tableName))
            {
                rangeBgn = Att.DateText(b.AddDays(-1));
                rangeEnd = Att.DateText(e.AddDays(-1));
            }
            else
            {
                rangeBgn = Att.DateText(b);
                rangeEnd = Att.DateText(e);
            }
        }

        private static string TableWhere(TransferTable t, string rangeBgn, string rangeEnd)
        {
            if (IsAccountCodeTable(t.DateField)) return string.Empty;
            return " WHERE [" + t.DateField + "] >= @rb AND [" + t.DateField + "] <= @re";
        }

        private static List<string> CommonColumns(SqlSession db, string tableName)
        {
            var target = tableName + "History";
            var rows = db.QueryRows(@"
SELECT c.name AS col
  FROM sys.columns c
 WHERE c.object_id = OBJECT_ID(N'dbo.' + @src)
   AND c.is_identity = 0 AND c.is_computed = 0
   AND EXISTS (SELECT 1 FROM sys.columns h WHERE h.object_id = OBJECT_ID(N'dbo.' + @tgt) AND h.name = c.name AND h.is_computed = 0)
 ORDER BY c.column_id", SqlSession.P("@src", tableName), SqlSession.P("@tgt", target));
            return rows.Select(r => Att.Str(r["col"])).Where(c => Regex.IsMatch(c, "^[A-Za-z0-9_]+$")).ToList();
        }

        private static int CountRows(SqlSession db, TransferTable t, string accountCode, string rangeBgn, string rangeEnd, bool history)
        {
            var table = "dbo.[" + t.TableName + (history ? "History" : string.Empty) + "]";
            if (IsAccountCodeTable(t.DateField))
            {
                return db.ScalarInt("SELECT COUNT(1) FROM " + table + " WHERE Account_Code=@ac", SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            }
            return db.ScalarInt("SELECT COUNT(1) FROM " + table + " WHERE [" + t.DateField + "] >= @rb AND [" + t.DateField + "] <= @re",
                SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
        }

        private static int MoveForwardOneTable(SqlSession db, TransferTable t, string accountCode, string rangeBgn, string rangeEnd)
        {
            var cols = CommonColumns(db, t.TableName);
            if (cols.Count == 0) return 0;
            var colList = string.Join(", ", cols.Select(c => "[" + c + "]"));
            var src = "dbo.[" + t.TableName + "]";
            var dst = "dbo.[" + t.TableName + "History]";
            var where = TableWhere(t, rangeBgn, rangeEnd);
            if (IsAccountCodeTable(t.DateField))
            {
                db.Exec("UPDATE " + src + " SET Account_Code=@ac", SqlSession.P("@ac", accountCode));
            }
            var copied = db.Exec("INSERT INTO " + dst + " (" + colList + ") SELECT " + colList + " FROM " + src + where,
                SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            db.Exec("DELETE FROM " + src + where,
                SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            return copied;
        }

        private static int MoveBackOneTable(SqlSession db, TransferTable t, string accountCode, string rangeBgn, string rangeEnd)
        {
            var cols = CommonColumns(db, t.TableName);
            if (cols.Count == 0) return 0;
            var colList = string.Join(", ", cols.Select(c => "[" + c + "]"));
            var src = "dbo.[" + t.TableName + "]";
            var dst = "dbo.[" + t.TableName + "History]";
            var where = TableWhere(t, rangeBgn, rangeEnd);
            if (IsAccountCodeTable(t.DateField))
            {
                db.Exec("DELETE FROM " + src);
            }
            else
            {
                db.Exec("DELETE FROM " + src + where, SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            }
            var copied = db.Exec("INSERT INTO " + src + " (" + colList + ") SELECT " + colList + " FROM " + dst + where,
                SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            db.Exec("DELETE FROM " + dst + where, SqlSession.P("@ac", accountCode), SqlSession.P("@rb", rangeBgn), SqlSession.P("@re", rangeEnd));
            return copied;
        }

        private static string LastMonthlyDate(SqlSession db)
        {
            return db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='LastMonthlyDate' ORDER BY Param_ID DESC") as string ?? string.Empty;
        }

        private static bool MonthlyGatePassed(SqlSession db, AccountRow account, out string gateMessage)
        {
            gateMessage = null;
            var raw = (LastMonthlyDate(db) ?? string.Empty).Trim();
            DateTime monthlyDate, bgn;
            if (raw.Length == 0 || !Att.IsDate(raw, out monthlyDate))
            {
                gateMessage = "尚未结算账套[" + account.AccountCode + "]的考勤月报表（LastMonthlyDate 为空），不能结转";
                return false;
            }
            if (!Att.IsDate(account.DateBgn, out bgn))
            {
                gateMessage = "账套起始日期非法，无法判断月报结算门槛";
                return false;
            }
            if (monthlyDate <= bgn)
            {
                gateMessage = "尚未结算账套[" + account.AccountCode + "]的考勤月报表（最后月报处理日 " + raw + " 不晚于账套起始日 " + account.DateBgn + "），不能结转";
                return false;
            }
            return true;
        }

        private static AttResult CheckNoRunningOp(SqlSession db)
        {
            var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2");
            if (running > 0) return AttResult.Fail(409, Att.CodeAccountState, "存在进行中的账套作业，请稍后刷新或完成续做");
            return null;
        }

        private static object BuildCarryContext(SqlSession db, AccountRow account, AttCarryForwardRequest req, DateTime dateEnd, DateTime newBgn,
            string newCode, string newName, string remark, string todayText, string gateMessage, bool gatePassed)
        {
            var tables = LoadTransferTables(db, "transfer");
            var rows = new List<object>();
            var total = 0;
            foreach (var t in tables)
            {
                string rb, re;
                ResolveRange(t.TableName, t.DateField, account.DateBgn, Att.DateText(dateEnd), out rb, out re);
                var activeCount = CountRows(db, t, account.AccountCode, rb, re, false);
                var historyCount = CountRows(db, t, account.AccountCode, rb, re, true);
                total += activeCount;
                rows.Add(new
                {
                    tableName = t.TableName,
                    dateField = t.DateField,
                    transferIndex = t.TransferIndex,
                    deleteIndex = t.DeleteIndex,
                    rowCount = activeCount,
                    historyRowCount = historyCount,
                    rangeBgn = IsAccountCodeTable(t.DateField) ? account.AccountCode : rb,
                    rangeEnd = IsAccountCodeTable(t.DateField) ? account.AccountCode : re,
                });
            }
            return new
            {
                account = ToDto(account),
                lastMonthlyDate = LastMonthlyDate(db),
                gatePassed = gatePassed,
                gateMessage = gateMessage,
                dateEnd = Att.DateText(dateEnd),
                newDateBgn = Att.DateText(newBgn),
                suggestedNewAccountCode = newCode,
                suggestedNewAccountName = newName,
                suggestedRemark = remark,
                today = todayText,
                tables = rows,
                totalRows = total,
                hasCarriedInAccount = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Flag=2") > 0,
                carriedInAccounts = db.QueryRows("SELECT Account_Code, Account_Name, Date_Bgn, Date_End FROM dbo.KQ_Account WHERE Account_Flag=2")
                    .Select(r => new { accountCode = Att.Str(r["Account_Code"]), accountName = Att.Str(r["Account_Name"]), dateBgn = Att.Str(r["Date_Bgn"]), dateEnd = Att.Str(r["Date_End"]) }).ToList(),
            };
        }

        private static void ResolveForwardDefaults(SqlSession db, AccountRow account, AttCarryForwardRequest req, string todayText,
            out DateTime dateEnd, out DateTime newBgn, out string newCode, out string newName, out string remark)
        {
            var today = DateTime.Today;
            DateTime.TryParseExact(todayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out today);
            DateTime bgn;
            if (!Att.IsDate(account.DateBgn, out bgn)) bgn = today;

            // CS 口径：终止日期固定取最后月报处理日 LastMonthlyDate，新账套起始日固定为终止日期 + 1。
            // 忽略前端传入的 DateEnd / NewDateBgn，避免绕过界面传入更晚日期，把尚未结算月报的数据提前搬走。
            // LastMonthlyDate 为空或非法时回退到"昨天"，由 MonthlyGatePassed 统一拦截，不会误放行。
            var monthlyText = (LastMonthlyDate(db) ?? string.Empty).Trim();
            DateTime defaultEnd;
            if (!Att.IsDate(monthlyText, out defaultEnd)) defaultEnd = today.AddDays(-1);
            if (defaultEnd < bgn) defaultEnd = bgn;
            dateEnd = defaultEnd;
            newBgn = dateEnd.AddDays(1);
            newCode = req == null ? string.Empty : Att.Trim(req.NewAccountCode);
            if (newCode.Length == 0) newCode = newBgn.ToString("yyyyMM", CultureInfo.InvariantCulture);
            newName = req == null ? string.Empty : Att.Trim(req.NewAccountName);
            if (newName.Length == 0) newName = newBgn.Year.ToString(CultureInfo.InvariantCulture) + "年" + newBgn.Month.ToString(CultureInfo.InvariantCulture) + "月账套";
            remark = req == null ? string.Empty : Att.Trim(req.Remark);
        }

        private static AttResult ValidateForward(SqlSession db, AccountRow account, AttCarryForwardRequest req, out DateTime dateEnd, out DateTime newBgn,
            out string newCode, out string newName, out string remark)
        {
            dateEnd = DateTime.MinValue; newBgn = DateTime.MinValue; newCode = null; newName = null; remark = null;
            var now = DateTime.Now;
            var todayText = Att.DateText(now);
            ResolveForwardDefaults(db, account, req, todayText, out dateEnd, out newBgn, out newCode, out newName, out remark);
            var today = now.Date;
            if (dateEnd >= today) return AttResult.Fail(400, "40002", "终止日期必须早于当前日期（与 CS 口径一致，须至少提前一天结转）");
            if (dateEnd < DateTime.ParseExact(account.DateBgn ?? todayText, "yyyy-MM-dd", CultureInfo.InvariantCulture)) return AttResult.Fail(400, "40002", "终止日期不得早于账套起始日期");
            if (newBgn <= dateEnd) return AttResult.Fail(400, "40002", "新账套起始日期必须晚于原账套终止日期");
            if (newBgn > today) return AttResult.Fail(400, "40002", "新账套起始日期不得晚于当前日期");
            // 前端已把两个日期置灰；若调用方绕过界面传入不同值，直接拒绝，确保 CS 口径唯一。
            if (req != null && !string.IsNullOrWhiteSpace(req.DateEnd) && Att.IsDate(req.DateEnd.Trim(), out var reqEnd) && reqEnd != dateEnd)
                return AttResult.Fail(400, "40002", "终止日期固定为最后月报处理日 " + Att.DateText(dateEnd) + "（与 CS 口径一致），不能修改");
            if (req != null && !string.IsNullOrWhiteSpace(req.NewDateBgn) && Att.IsDate(req.NewDateBgn.Trim(), out var reqBgn) && reqBgn != newBgn)
                return AttResult.Fail(400, "40002", "新账套起始日期固定为终止日期+1（" + Att.DateText(newBgn) + "），不能修改");
            newCode = newCode.ToUpperInvariant();
            if (!Regex.IsMatch(newCode, "^[0-9]{1,10}$")) return AttResult.Fail(400, "40001", "新账套代号必填且仅允许数字，最长 10 位");
            if (Att.DbLen(newName) == 0 || Att.DbLen(newName) > 40) return AttResult.Fail(400, "40001", "新账套名称必填且不超过 40 字节");
            if (string.Equals(newCode, account.AccountCode, StringComparison.OrdinalIgnoreCase)) return AttResult.Fail(409, Att.CodeAccountDuplicate, "新账套代号不得复用原账套代号[" + account.AccountCode + "]");
            var hasCarriedIn = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Flag=2") > 0;
            var dupSql = hasCarriedIn
                ? "SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c AND Account_Flag<>0"
                : "SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c";
            if (db.ScalarInt(dupSql, SqlSession.P("@c", newCode)) > 0)
                return AttResult.Fail(409, Att.CodeAccountDuplicate, "新账套代号[" + newCode + "]已存在，请更换代号");
            return null;
        }

        public static AttResult CarryForwardPreview(string code, AttCarryForwardRequest req)
        {
            using (var db = SqlAccess.Open())
            {
                var account = LoadAccounts(db).FirstOrDefault(a => string.Equals(a.AccountCode, (code ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                if (account.AccountFlag != 0) return AttResult.Fail(409, Att.CodeAccountState, "账套[" + account.AccountCode + "]不是当前未结转账套，不能结转");
                var running = CheckNoRunningOp(db);
                if (running != null) return running;

                DateTime dateEnd, newBgn; string newCode, newName, remark;
                var invalid = ValidateForward(db, account, req, out dateEnd, out newBgn, out newCode, out newName, out remark);
                string gateMessage; var gatePassed = MonthlyGatePassed(db, account, out gateMessage);
                if (!gatePassed) return AttResult.Fail(409, Att.CodeMonthlyGate, gateMessage);
                if (invalid != null) return invalid;
                var data = BuildCarryContext(db, account, req, dateEnd, newBgn, newCode, newName, remark, Att.DateText(DateTime.Today), gateMessage, gatePassed);
                return AttResult.Success(data);
            }
        }

        public static AttResult CarryForward(string code, AttCarryForwardRequest req, string userNo)
        {
            if (req == null || !req.ConfirmCsExited)
                return AttResult.Fail(400, Att.CodeConfirm, "请先确认 CS 端考勤子系统（Attendance.exe）已退出，再执行结转");
            using (var db = SqlAccess.Open())
            {
                var account = LoadAccounts(db).FirstOrDefault(a => string.Equals(a.AccountCode, (code ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                if (account.AccountFlag != 0) return AttResult.Fail(409, Att.CodeAccountState, "账套[" + account.AccountCode + "]不是当前未结转账套，不能结转");
                var running = CheckNoRunningOp(db);
                if (running != null) return running;

                DateTime dateEnd, newBgn; string newCode, newName, remark;
                var invalid = ValidateForward(db, account, req, out dateEnd, out newBgn, out newCode, out newName, out remark);
                if (invalid != null) return invalid;
                string gateMessage;
                if (!MonthlyGatePassed(db, account, out gateMessage)) return AttResult.Fail(409, Att.CodeMonthlyGate, gateMessage);

                if (!Att.TryAppLock(db, LockAccountOp, 0))
                    return AttResult.Fail(409, Att.CodeAccountState, "已有账套结转/转入/删除作业正在执行，请稍后重试");

                var lockHeld = true;
                long opId = 0;
                try
                {
                    // 锁内复核：状态、门槛、互斥
                    account = LoadAccounts(db).FirstOrDefault(a => string.Equals(a.AccountCode, account.AccountCode, StringComparison.OrdinalIgnoreCase));
                    if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                    if (account.AccountFlag != 0) return AttResult.Fail(409, Att.CodeAccountState, "账套状态已发生变化，请刷新后重试");
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2") > 0) return AttResult.Fail(409, Att.CodeAccountState, "存在进行中的账套作业，请稍后重试");
                    if (!MonthlyGatePassed(db, account, out gateMessage)) return AttResult.Fail(409, Att.CodeMonthlyGate, gateMessage);

                    var resumeStep = req.ResumeFromStep.HasValue ? Math.Max(0, req.ResumeFromStep.Value) : 0;
                    var opType = resumeStep > 0 ? 5 : 2;
                    var beforeText = "结转 " + account.AccountCode + " [" + account.DateBgn + " ~ " + Att.DateText(dateEnd) + "] → 新账套 " + newCode + " " + newName;
                    opId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqAccountOp(Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message)
VALUES (@c, @t, @s, NULL, 0, 2, @u, GETDATE(), @m); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                        SqlSession.P("@c", account.AccountCode), SqlSession.P("@t", opType), SqlSession.P("@s", resumeStep),
                        SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@m", beforeText)), CultureInfo.InvariantCulture);

                    var tables = LoadTransferTables(db, "transfer");
                    var summary = new List<object>();
                    var currentStep = resumeStep;
                    var processedAny = resumeStep > 0;
                    foreach (var t in tables)
                    {
                        if (t.TransferIndex <= resumeStep) continue;
                        processedAny = true;
                        currentStep = t.TransferIndex;
                        string rb, re;
                        ResolveRange(t.TableName, t.DateField, account.DateBgn, Att.DateText(dateEnd), out rb, out re);
                        db.Begin();
                        try
                        {
                            var activeBefore = CountRows(db, t, account.AccountCode, rb, re, false);
                            var histBefore = CountRows(db, t, account.AccountCode, rb, re, true);
                            int moved;
                            var skipped = false;
                            if (histBefore > 0 && activeBefore == 0)
                            {
                                moved = histBefore; skipped = true;
                            }
                            else
                            {
                                moved = MoveForwardOneTable(db, t, account.AccountCode, rb, re);
                            }
                            db.Exec("UPDATE dbo.BS_KqAccountOp SET Step=@s, Table_Name=@tn, Row_Count=@n, Message=@m WHERE ID_KEY=@id",
                                SqlSession.P("@s", t.TransferIndex), SqlSession.P("@tn", t.TableName), SqlSession.P("@n", moved),
                                SqlSession.P("@m", Att.Cut((skipped ? "已完成，跳过：" : "") + t.TableName + " " + moved + " 行", 400)),
                                SqlSession.P("@id", opId));
                            db.Commit();
                            summary.Add(new { tableName = t.TableName, transferIndex = t.TransferIndex, rowCount = moved, status = skipped ? "skipped" : "done" });
                        }
                        catch (Exception ex)
                        {
                            db.Rollback();
                            db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=1, Step=@s, Table_Name=@tn, Message=@m WHERE ID_KEY=@id",
                                SqlSession.P("@s", currentStep), SqlSession.P("@tn", t.TableName), SqlSession.P("@m", Att.Cut("表 " + t.TableName + " 搬迁失败：" + ex.Message, 400)),
                                SqlSession.P("@id", opId));
                            Att.Audit(db, userNo, "account", "carry-forward", "KQ_Account", account.AccountCode, null, beforeText, "结转失败于 " + t.TableName + "：" + ex.Message);
                            return AttResult.Fail(500, "40932", "结转在表 " + t.TableName + " 失败，已完成表已保存，可从该表续做：" + ex.Message,
                                new { opId = opId, failedTable = t.TableName, failedStep = currentStep, resumeFromStep = Math.Max(resumeStep, currentStep - 1), summary = summary });
                        }
                    }

                    // 所有表完成后，账套行切换放在单独事务
                    db.Begin();
                    try
                    {
                        var hasCarriedIn = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Flag=2") > 0;
                        if (hasCarriedIn)
                        {
                            db.Exec("UPDATE dbo.KQ_Account SET Account_Flag=1, Date_End=@e, User_No=@u, Update_Date=GETDATE() WHERE Account_Flag=2",
                                SqlSession.P("@e", Att.DateText(dateEnd)), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            var affected = db.Exec(@"UPDATE dbo.KQ_Account SET Date_Bgn=@b, Account_Code=@c, Account_Name=@n, Remark=@r, Account_Date=GETDATE(), User_No=@u, Update_Date=GETDATE()
WHERE Account_Flag=0", SqlSession.P("@b", Att.DateText(newBgn)), SqlSession.P("@c", newCode), SqlSession.P("@n", newName),
                                SqlSession.P("@r", Att.Cut(remark, 100)), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            if (affected != 1) throw new InvalidOperationException("未找到唯一的当前账套，账套切换失败（可能已被他人修改）");
                        }
                        else
                        {
                            var affected = db.Exec("UPDATE dbo.KQ_Account SET Account_Flag=1, Date_End=@e, User_No=@u, Update_Date=GETDATE() WHERE Account_Code=@c AND Account_Flag=0",
                                SqlSession.P("@e", Att.DateText(dateEnd)), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@c", account.AccountCode));
                            if (affected != 1) throw new InvalidOperationException("原账套状态已变化，账套切换失败");
                            db.Exec(@"INSERT INTO dbo.KQ_Account(Account_Code, Account_Name, Account_Date, Date_Bgn, Date_End, Account_Flag, Remark, User_No, Update_Date)
VALUES (@c, @n, GETDATE(), @b, NULL, 0, @r, @u, GETDATE())",
                                SqlSession.P("@c", newCode), SqlSession.P("@n", newName), SqlSession.P("@b", Att.DateText(newBgn)),
                                SqlSession.P("@r", Att.Cut(remark, 100)), SqlSession.P("@u", Att.Cut(userNo, 20)));
                        }
                        var finalStep = tables.Count == 0 ? 0 : tables.Max(x => x.TransferIndex);
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Step=@s, Table_Name='KQ_Account', Row_Count=@n, Result=0, Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@s", finalStep), SqlSession.P("@n", summary.Count), SqlSession.P("@m", Att.Cut("结转完成：" + beforeText, 400)), SqlSession.P("@id", opId));
                        Att.Audit(db, userNo, "account", "carry-forward", "KQ_Account", account.AccountCode, null, beforeText, "结转完成");
                        db.Commit();
                    }
                    catch (Exception ex)
                    {
                        db.Rollback();
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=1, Table_Name='KQ_Account', Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@m", Att.Cut("数据已搬完，账套切换失败：" + ex.Message, 400)), SqlSession.P("@id", opId));
                        return AttResult.Fail(500, "40932", "各表数据已搬迁完成，但账套切换失败，可从最后一步续做：" + ex.Message,
                            new { opId = opId, failedTable = "KQ_Account", failedStep = tables.Count == 0 ? 0 : tables.Max(x => x.TransferIndex), summary = summary });
                    }

                    var newAccount = LoadAccounts(db).FirstOrDefault(a => a.AccountCode == newCode);
                    return AttResult.Success(new
                    {
                        opId = opId,
                        account = newAccount == null ? null : ToDto(newAccount),
                        previousAccountCode = account.AccountCode,
                        newAccountCode = newCode,
                        newAccountName = newName,
                        newDateBgn = Att.DateText(newBgn),
                        dateEnd = Att.DateText(dateEnd),
                        tables = summary,
                        totalRows = summary.Count == 0 ? 0 : summary.Sum(x => Convert.ToInt32(x.GetType().GetProperty("rowCount").GetValue(x, null))),
                        message = "账套结转完成",
                    });
                }
                finally
                {
                    if (lockHeld) Att.ReleaseAppLock(db, LockAccountOp);
                }
            }
        }

        public static AttResult CarryInPreview(string code)
        {
            using (var db = SqlAccess.Open())
            {
                code = (code ?? string.Empty).Trim();
                var accounts = LoadAccounts(db);
                var account = accounts.FirstOrDefault(a => string.Equals(a.AccountCode, code, StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                var last = accounts.OrderBy(a => a.IdKey).LastOrDefault();
                var latest = last != null && string.Equals(last.AccountCode, account.AccountCode, StringComparison.OrdinalIgnoreCase);
                var active = accounts.FirstOrDefault(a => a.AccountFlag == 0);
                var reasons = new List<string>();
                if (!latest) reasons.Add("只能转入账套列表中最后一条账套");
                if (account.AccountFlag == 2) reasons.Add("该账套已经被转入，不能重复转入");
                else if (account.AccountFlag == 0) reasons.Add("当前活动账套尚未结转，不能转入");
                if (active == null) reasons.Add("当前不存在 Account_Flag=0 的活动账套，无法回写起始日期");
                if (string.IsNullOrEmpty(account.DateEnd)) reasons.Add("账套缺少终止日期，无法确定回搬区间");

                DateTime bgn, end;
                var validDates = Att.IsDate(account.DateBgn, out bgn) && Att.IsDate(account.DateEnd, out end) && end >= bgn;
                if (!validDates) reasons.Add("账套区间非法，无法预演");

                var tables = LoadTransferTables(db, "transfer");
                var rows = new List<object>();
                var total = 0;
                foreach (var t in tables)
                {
                    string rb = account.DateBgn, re = account.DateEnd;
                    if (!IsAccountCodeTable(t.DateField)) ResolveRange(t.TableName, t.DateField, account.DateBgn, account.DateEnd, out rb, out re);
                    var hist = (validDates || IsAccountCodeTable(t.DateField)) ? CountRows(db, t, account.AccountCode, rb, re, true) : 0;
                    total += hist;
                    rows.Add(new
                    {
                        tableName = t.TableName,
                        dateField = t.DateField,
                        transferIndex = t.TransferIndex,
                        rowCount = hist,
                        rangeBgn = IsAccountCodeTable(t.DateField) ? account.AccountCode : rb,
                        rangeEnd = IsAccountCodeTable(t.DateField) ? account.AccountCode : re,
                    });
                }
                return AttResult.Success(new
                {
                    account = ToDto(account),
                    canCarryIn = reasons.Count == 0,
                    reasons = reasons,
                    isLatest = latest,
                    activeAccountCode = active == null ? null : active.AccountCode,
                    activeDateBgnBefore = active == null ? null : active.DateBgn,
                    activeDateBgnAfter = account.DateBgn,
                    tables = rows,
                    totalRows = total,
                });
            }
        }

        public static AttResult CarryIn(string code, AttCarryInRequest req, string userNo)
        {
            if (req == null || !req.ConfirmCsExited)
                return AttResult.Fail(400, Att.CodeConfirm, "请先确认 CS 端考勤子系统（Attendance.exe）已退出，再执行转入");
            using (var db = SqlAccess.Open())
            {
                code = (code ?? string.Empty).Trim();
                var accounts = LoadAccounts(db);
                var account = accounts.FirstOrDefault(a => string.Equals(a.AccountCode, code, StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                var last = accounts.OrderBy(a => a.IdKey).LastOrDefault();
                if (last == null || !string.Equals(last.AccountCode, account.AccountCode, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeNotLatest, "只能转入账套列表中最后一条账套");
                if (account.AccountFlag == 2) return AttResult.Fail(409, Att.CodeAccountState, "账套[" + account.AccountCode + "]已经被转入，不能重复转入");
                if (account.AccountFlag != 1) return AttResult.Fail(409, Att.CodeAccountState, "仅已结转账套可以转入");
                if (accounts.Count(a => a.AccountFlag == 0) == 0) return AttResult.Fail(409, Att.CodeAccountState, "当前不存在未结转账套，无法转入");
                var running = CheckNoRunningOp(db);
                if (running != null) return running;
                DateTime bgn, end;
                if (!Att.IsDate(account.DateBgn, out bgn) || !Att.IsDate(account.DateEnd, out end) || end < bgn)
                    return AttResult.Fail(409, Att.CodeAccountState, "账套起止日期非法，无法确定回搬区间");

                if (!Att.TryAppLock(db, LockAccountOp, 0))
                    return AttResult.Fail(409, Att.CodeAccountState, "已有账套结转/转入/删除作业正在执行，请稍后重试");
                long opId = 0;
                try
                {
                    // 锁内复核
                    accounts = LoadAccounts(db);
                    account = accounts.FirstOrDefault(a => string.Equals(a.AccountCode, account.AccountCode, StringComparison.OrdinalIgnoreCase));
                    last = accounts.OrderBy(a => a.IdKey).LastOrDefault();
                    if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                    if (last == null || !string.Equals(last.AccountCode, account.AccountCode, StringComparison.OrdinalIgnoreCase)) return AttResult.Fail(409, Att.CodeNotLatest, "只能转入账套列表中最后一条账套");
                    if (account.AccountFlag == 2) return AttResult.Fail(409, Att.CodeAccountState, "该账套已经被转入，不能重复转入");
                    if (account.AccountFlag != 1) return AttResult.Fail(409, Att.CodeAccountState, "仅已结转账套可以转入");
                    if (accounts.Count(a => a.AccountFlag == 0) == 0) return AttResult.Fail(409, Att.CodeAccountState, "当前不存在未结转账套，无法转入");
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2") > 0) return AttResult.Fail(409, Att.CodeAccountState, "存在进行中的账套作业，请稍后重试");

                    var resumeStep = req.ResumeFromStep.HasValue ? Math.Max(0, req.ResumeFromStep.Value) : 0;
                    var opType = resumeStep > 0 ? 6 : 3;
                    var beforeText = "转入 " + account.AccountCode + " [" + account.DateBgn + " ~ " + account.DateEnd + "]";
                    opId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqAccountOp(Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message)
VALUES (@c, @t, @s, NULL, 0, 2, @u, GETDATE(), @m); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                        SqlSession.P("@c", account.AccountCode), SqlSession.P("@t", opType), SqlSession.P("@s", resumeStep),
                        SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@m", beforeText)), CultureInfo.InvariantCulture);

                    var tables = LoadTransferTables(db, "transfer");
                    var summary = new List<object>();
                    foreach (var t in tables)
                    {
                        if (t.TransferIndex <= resumeStep) continue;
                        string rb, re;
                        if (IsAccountCodeTable(t.DateField)) { rb = account.AccountCode; re = account.AccountCode; }
                        else ResolveRange(t.TableName, t.DateField, account.DateBgn, account.DateEnd, out rb, out re);
                        db.Begin();
                        try
                        {
                            var histBefore = CountRows(db, t, account.AccountCode, rb, re, true);
                            var activeBefore = CountRows(db, t, account.AccountCode, rb, re, false);
                            int moved;
                            var skipped = false;
                            if (histBefore == 0 && activeBefore > 0)
                            {
                                moved = activeBefore; skipped = true;
                            }
                            else
                            {
                                moved = MoveBackOneTable(db, t, account.AccountCode, rb, re);
                            }
                            db.Exec("UPDATE dbo.BS_KqAccountOp SET Step=@s, Table_Name=@tn, Row_Count=@n, Message=@m WHERE ID_KEY=@id",
                                SqlSession.P("@s", t.TransferIndex), SqlSession.P("@tn", t.TableName), SqlSession.P("@n", moved),
                                SqlSession.P("@m", Att.Cut((skipped ? "已完成，跳过：" : "") + t.TableName + " " + moved + " 行", 400)), SqlSession.P("@id", opId));
                            db.Commit();
                            summary.Add(new { tableName = t.TableName, transferIndex = t.TransferIndex, rowCount = moved, status = skipped ? "skipped" : "done" });
                        }
                        catch (Exception ex)
                        {
                            db.Rollback();
                            db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=1, Step=@s, Table_Name=@tn, Message=@m WHERE ID_KEY=@id",
                                SqlSession.P("@s", t.TransferIndex), SqlSession.P("@tn", t.TableName), SqlSession.P("@m", Att.Cut("表 " + t.TableName + " 回搬失败：" + ex.Message, 400)), SqlSession.P("@id", opId));
                            Att.Audit(db, userNo, "account", "carry-in", "KQ_Account", account.AccountCode, null, beforeText, "转入失败于 " + t.TableName + "：" + ex.Message);
                            return AttResult.Fail(500, "40932", "转入在表 " + t.TableName + " 失败，可续做：" + ex.Message,
                                new { opId = opId, failedTable = t.TableName, failedStep = t.TransferIndex, resumeFromStep = Math.Max(resumeStep, t.TransferIndex - 1), summary = summary });
                        }
                    }

                    db.Begin();
                    try
                    {
                        var affected = db.Exec("UPDATE dbo.KQ_Account SET Account_Flag=2, User_No=@u, Update_Date=GETDATE() WHERE Account_Code=@c AND Account_Flag=1",
                            SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@c", account.AccountCode));
                        if (affected != 1) throw new InvalidOperationException("目标账套状态已变化，转入失败");
                        db.Exec("UPDATE dbo.KQ_Account SET Date_Bgn=@b, User_No=@u, Update_Date=GETDATE() WHERE Account_Flag=0",
                            SqlSession.P("@b", account.DateBgn), SqlSession.P("@u", Att.Cut(userNo, 20)));
                        var finalStep = tables.Count == 0 ? 0 : tables.Max(x => x.TransferIndex);
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Step=@s, Table_Name='KQ_Account', Row_Count=@n, Result=0, Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@s", finalStep), SqlSession.P("@n", summary.Count), SqlSession.P("@m", Att.Cut("转入完成：" + beforeText, 400)), SqlSession.P("@id", opId));
                        Att.Audit(db, userNo, "account", "carry-in", "KQ_Account", account.AccountCode, null, beforeText, "转入完成，当前账套起始日期回写为 " + account.DateBgn);
                        db.Commit();
                    }
                    catch (Exception ex)
                    {
                        db.Rollback();
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=1, Table_Name='KQ_Account', Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@m", Att.Cut("数据已回搬，账套状态更新失败：" + ex.Message, 400)), SqlSession.P("@id", opId));
                        return AttResult.Fail(500, "40932", "各表数据已回搬完成，但账套状态更新失败，可续做：" + ex.Message,
                            new { opId = opId, failedTable = "KQ_Account", failedStep = tables.Count == 0 ? 0 : tables.Max(x => x.TransferIndex), summary = summary });
                    }

                    var updated = LoadAccounts(db).FirstOrDefault(a => a.AccountCode == account.AccountCode);
                    var activeAfter = LoadAccounts(db).FirstOrDefault(a => a.AccountFlag == 0);
                    return AttResult.Success(new
                    {
                        opId = opId,
                        account = updated == null ? null : ToDto(updated),
                        activeAccountCode = activeAfter == null ? null : activeAfter.AccountCode,
                        activeDateBgn = activeAfter == null ? null : activeAfter.DateBgn,
                        tables = summary,
                        message = "账套转入完成",
                    });
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockAccountOp);
                }
            }
        }

        public static AttResult Delete(string code, AttConfirmRequest req, string headerCode, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                code = (code ?? string.Empty).Trim();
                var account = LoadAccounts(db).FirstOrDefault(a => string.Equals(a.AccountCode, code, StringComparison.OrdinalIgnoreCase));
                if (account == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                if (account.AccountFlag != 1) return AttResult.Fail(409, Att.CodeAccountState, "只能删除已结转（Account_Flag=1）的账套，当前状态：" + Att.FlagText(account.AccountFlag));
                if (string.Equals(code, (headerCode ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeAccountState, "不能删除当前正在使用的账套");
                if (req == null || !string.Equals((req.ConfirmCode ?? string.Empty).Trim(), account.AccountCode, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(400, Att.CodeConfirm, "请输入要删除的账套代号[" + account.AccountCode + "]以确认删除");
                var running = CheckNoRunningOp(db);
                if (running != null) return running;
                DateTime bgn, end;
                if (!Att.IsDate(account.DateBgn, out bgn) || !Att.IsDate(account.DateEnd, out end) || end < bgn)
                    return AttResult.Fail(409, Att.CodeAccountState, "账套起止日期非法，无法删除历史数据");

                if (!Att.TryAppLock(db, LockAccountOp, 0))
                    return AttResult.Fail(409, Att.CodeAccountState, "已有账套结转/转入/删除作业正在执行，请稍后重试");
                long deleteOpId = 0;
                try
                {
                    var tables = LoadTransferTables(db, "delete");
                    var lockCode = LoadAccounts(db).FirstOrDefault(a => a.AccountCode == account.AccountCode);
                    if (lockCode == null) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                    if (lockCode.AccountFlag != 1) return AttResult.Fail(409, Att.CodeAccountState, "账套状态已发生变化，请刷新后重试");
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2") > 0) return AttResult.Fail(409, Att.CodeAccountState, "存在进行中的账套作业，请稍后重试");
                    deleteOpId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqAccountOp(Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message)
VALUES (@c, 4, 0, NULL, 0, 2, @u, GETDATE(), @m); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                        SqlSession.P("@c", account.AccountCode), SqlSession.P("@u", Att.Cut(userNo, 20)),
                        SqlSession.P("@m", "删除已结转账套 " + account.AccountCode + " [" + account.DateBgn + "~" + account.DateEnd + "]")), CultureInfo.InvariantCulture);

                    db.Begin();
                    try
                    {
                        var summary = new List<object>();
                        var totalRows = 0;
                        foreach (var t in tables)
                        {
                            var dst = "dbo.[" + t.TableName + "History]";
                            int affected;
                            if (IsAccountCodeTable(t.DateField))
                            {
                                affected = db.Exec("DELETE FROM " + dst + " WHERE Account_Code=@c", SqlSession.P("@c", account.AccountCode));
                            }
                            else
                            {
                                affected = db.Exec("DELETE FROM " + dst + " WHERE [" + t.DateField + "] >= @b AND [" + t.DateField + "] <= @e",
                                    SqlSession.P("@c", account.AccountCode), SqlSession.P("@b", account.DateBgn), SqlSession.P("@e", account.DateEnd));
                            }
                            totalRows += affected;
                            summary.Add(new { tableName = t.TableName, deleteIndex = t.DeleteIndex, rowCount = affected });
                            db.Exec("UPDATE dbo.BS_KqAccountOp SET Step=@s, Table_Name=@tn, Row_Count=@n, Message=@m WHERE ID_KEY=@id",
                                SqlSession.P("@s", t.DeleteIndex), SqlSession.P("@tn", t.TableName), SqlSession.P("@n", affected),
                                SqlSession.P("@m", Att.Cut("删除历史数据：" + t.TableName + " " + affected + " 行", 400)),
                                SqlSession.P("@id", deleteOpId));
                        }
                        var deleted = db.Exec("DELETE FROM dbo.KQ_Account WHERE Account_Code=@c AND Account_Flag=1", SqlSession.P("@c", account.AccountCode));
                        if (deleted != 1) throw new InvalidOperationException("账套行删除失败，可能已被他人删除或状态变化");
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=0, Table_Name='KQ_Account', Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@m", Att.Cut("账套及历史数据已删除，共 " + totalRows + " 行", 400)), SqlSession.P("@id", deleteOpId));
                        Att.Audit(db, userNo, "account", "delete", "KQ_Account", account.AccountCode,
                            account.AccountCode + " " + account.AccountName + " [" + account.DateBgn + "~" + account.DateEnd + "]", null,
                            "删除已结转账套，表数 " + summary.Count + "，总行数 " + totalRows + "，明细：" + string.Join(";", summary.Select(x => x.GetType().GetProperty("tableName").GetValue(x, null) + "=" + x.GetType().GetProperty("rowCount").GetValue(x, null))));
                        db.Commit();
                        return AttResult.Success(new { accountCode = account.AccountCode, tables = summary, totalRows = totalRows, message = "已结转账套已删除" });
                    }
                    catch (Exception ex)
                    {
                        db.Rollback();
                        db.Exec("UPDATE dbo.BS_KqAccountOp SET Result=1, Message=@m WHERE ID_KEY=@id",
                            SqlSession.P("@m", Att.Cut("删除失败，已回滚：" + ex.Message, 400)), SqlSession.P("@id", deleteOpId));
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockAccountOp);
                }
            }
        }

        public static AttResult Ops(string code, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                code = (code ?? string.Empty).Trim();
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c", SqlSession.P("@c", code)) > 0;
                if (!exists) return AttResult.Fail(404, "40401", "账套不存在或已被删除");
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Account_Code=@c", SqlSession.P("@c", code));
                // SQL Server 2008 兼容：ROW_NUMBER 分页，不使用 OFFSET/FETCH
                var rows = db.QueryRows(@"
SELECT ID_KEY, Account_Code, Op_Type, Step, Table_Name, Row_Count, Result, Operator, Op_Time, Message
  FROM (SELECT o.*, ROW_NUMBER() OVER (ORDER BY ID_KEY DESC) AS rn FROM dbo.BS_KqAccountOp o WHERE Account_Code=@c) t
 WHERE t.rn BETWEEN @s AND @e ORDER BY ID_KEY DESC",
                    SqlSession.P("@c", code), SqlSession.P("@s", (page - 1) * pageSize + 1), SqlSession.P("@e", page * pageSize));
                return AttResult.Success(new { items = rows.Select(MapOp).Select(ToOpDto).ToList(), total = total, page = page, pageSize = pageSize });
            }
        }
    }
}
