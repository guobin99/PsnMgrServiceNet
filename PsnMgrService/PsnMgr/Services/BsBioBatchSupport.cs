using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 生物识别批次的执行器：受理时写 BS_BioSyncLog（End_Time 为空表示进行中）并加设备锁，
    /// 然后在本类里后台发指令、回写计数与失败明细、释放锁（文档 13.6）。
    /// 组间无事务关系，失败不回滚已完成的人员——与硬件写入不可回滚的特性一致。
    /// </summary>
    public static class BioBatch
    {
        public const int OpUpload = 1;      // 上传人员
        public const int OpDownload = 2;    // 下载人员
        public const int OpDelete = 3;      // 删除终端人员
        public const int OpClear = 4;       // 清空终端
        public const int OpUnenroll = 5;    // 注销特征
        public const int OpEnroll = 9;      // 采集特征

        public static string OpText(int opType)
        {
            switch (opType)
            {
                case OpUpload: return "上传人员";
                case OpDownload: return "下载人员";
                case OpDelete: return "删除终端人员";
                case OpClear: return "清空终端";
                case OpUnenroll: return "注销特征";
                case OpEnroll: return "采集特征";
                default: return "未知动作";
            }
        }

        /// <summary>
        /// 受理一个批次：锁设备 → 写批次 → 起后台执行。返回批次号与是否已交给服务端。
        /// 未配置消费服务时批次直接结束并计入失败，不阻塞请求（与 3.5 的降级口径一致）。
        /// </summary>
        public static (string batchNo, bool running, string message) Accept(
            SqlSession db, string mocNo, int opType, string actionName, bool increment, int personTotal,
            IReadOnlyCollection<object> skipped, string userNo, string ids = null)
        {
            var locked = MocLock.Acquire(db, mocNo);
            if (locked == 0)
            {
                // 锁被占但没有未结束的批次，说明上次进程中断/异常没走到 Release（重启后端时常见）。
                // 自愈：清掉悬挂锁再抢一次，避免整台终端从此无法下发。
                var runningBatch = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.BS_BioSyncLog WHERE MOC_No = @moc AND End_Time IS NULL",
                    SqlSession.P("@moc", mocNo));
                if (runningBatch == 0)
                {
                    db.Exec("UPDATE dbo.BS_MocExt SET Sync_Lock = 0 WHERE MOC_No = @moc AND ISNULL(Sync_Lock, 0) = 1",
                        SqlSession.P("@moc", mocNo));
                    locked = MocLock.Acquire(db, mocNo);
                }
            }
            if (locked == 0)
                throw new BioBusyException();

            // 服务端把名单进度写在 st_moc_upload_name_log（state=0 待执行 / 1 成功 / -1 失败）。
            // 全量下发要几十分钟，客户端等待超时后 BS 已释放锁，但服务端仍在推送；
            // 此时若再下发/清空，会和进行中的推送并发写同一台终端，故用这张表兜底拦截。
            var pending = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.st_moc_upload_name_log
 WHERE moc_no = @moc AND state = 0 AND upload_time > DATEADD(minute, -180, GETDATE())",
                SqlSession.P("@moc", mocNo));
            if (pending > 0)
            {
                MocLock.Release(db, mocNo);
                throw new BioBusyException(string.Format(CultureInfo.InvariantCulture,
                    "终端还有 {0} 条名单在服务端排队或下传中，请等待完成后再试", pending));
            }

            var batchNo = "BIO" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                          + mocNo.Replace(" ", string.Empty);
            string addressError;
            var address = MocService.Resolve(db, out addressError);
            var running = address != null;

            var detail = JsonConvert.SerializeObject(new
            {
                skipped,
                service = address == null ? null : address.host + ":" + address.port.ToString(CultureInfo.InvariantCulture),
                note = running
                    ? "批次已受理，由消费服务逐台推送"
                    : (addressError ?? "未配置消费服务地址，批次转待人工执行"),
            });

            // 主键随 INSERT 同语句取回，避免 SCOPE_IDENTITY() 跨命令失效返回 0（后台 Start(0) 找不到批次）
            var logId = db.ScalarInt(@"INSERT INTO dbo.BS_BioSyncLog (MOC_No, Batch_No, Op_Type, Person_Total, Success_Count, Fail_Count, Start_Time, End_Time, Detail, Operator)
OUTPUT INSERTED.Log_ID
VALUES (@moc, @batch, @op, @total, 0, @fail, GETDATE(), @endTime, @detail, @user)",
                SqlSession.P("@moc", mocNo),
                SqlSession.P("@batch", ConsumeRules.Cut(batchNo, 30)),
                SqlSession.P("@op", opType),
                SqlSession.P("@total", personTotal),
                SqlSession.P("@fail", running ? 0 : personTotal),
                SqlSession.P("@endTime", running ? DBNull.Value : (object)DateTime.Now),
                SqlSession.P("@detail", detail),
                SqlSession.P("@user", ConsumeRules.Cut(userNo, 20)));
            if (running)
            {
                Start(logId, mocNo, actionName, increment, ids);
                return (batchNo, true, "批次已受理，可在下发记录中查看进度");
            }

            MocLock.Release(db, mocNo);
            return (batchNo, false, addressError ?? "未配置消费服务地址，批次已记录为待人工执行");
        }

        /// <summary>后台执行：独立会话，执行完回写计数并释放设备锁。</summary>
        public static void Start(int logId, string mocNo, string actionName, bool increment, string ids = null)
        {
            Task.Run(() =>
            {
                try
                {
                    using (var db = SqlAccess.Open())
                    {
                        Run(db, logId, mocNo, actionName, increment, ids);
                    }
                }
                catch
                {
                    // 逐台结果已在 Run 内部落库，这里防止线程异常影响进程
                }
            });
        }

        public static void Run(SqlSession db, int logId, string mocNo, string actionName, bool increment, string ids = null)
        {
            var mapJson = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.ActionMap'") as string;
            string addressError;
            var address = MocService.Resolve(db, out addressError);

            MocCommandResult result;
            if (address == null)
            {
                result = new MocCommandResult { ok = false, message = addressError ?? "无法确定消费服务地址" };
            }
            else
            {
                // 传 0 表示按动作取默认超时：PushList 全量名单要逐人下发，1413 人也远超 60s；
                // 早先固定 60s，名单下发必然超时并把整批记为失败（终端侧其实还在继续下传）。
                // ids 是 ST_Person.Person_ID 逗号列表，服务端据此只处理选中人员；为空则整台全量。
                // CS 的 fnExecServerCmd 把 ID 按 240 字符一段分批发送；这里同样分批，避免一次写十几 KB
                // 的报文被服务端接收缓冲截断（截断后会变成半截 ID，SQL IN 直接报错）。
                // 带 IDS 时服务端按 inc=false 逐人强制下发（与 CS 的 fnExecServerCmd(3,1,ID) 一致：
                // wire mode=1 → 服务端 iMode=0 → inc=false）。若传 inc=true，服务端会跳过“无变化”的人，
                // 「重新下传失败名单」就会一条也不发却回成功。
                var effectiveIncrement = string.IsNullOrWhiteSpace(ids) && increment;
                var idList = SplitIds(ids);
                if (idList.Count == 0)
                {
                    result = MocCommand.Send(address, actionName, mocNo, effectiveIncrement, mapJson, "FpManager", 0, null);
                }
                else
                {
                    var ok = true;
                    var messages = new List<string>();
                    foreach (var chunk in ChunkIds(idList))
                    {
                        var one = MocCommand.Send(address, actionName, mocNo, effectiveIncrement, mapJson, "FpManager", 0, chunk);
                        messages.Add(one.message);
                        if (!one.ok)
                        {
                            ok = false;
                            break;
                        }
                    }
                    result = new MocCommandResult { ok = ok, message = string.Join("；", messages.Distinct()) };
                }
            }

            var total = db.ScalarInt("SELECT Person_Total FROM dbo.BS_BioSyncLog WHERE Log_ID = @id", SqlSession.P("@id", logId));
            var success = result.ok ? total : 0;
            var fail = total - success;

            var previous = db.Scalar("SELECT Detail FROM dbo.BS_BioSyncLog WHERE Log_ID = @id", SqlSession.P("@id", logId)) as string;
            var detail = string.IsNullOrWhiteSpace(previous)
                ? JsonConvert.SerializeObject(new { message = result.message })
                : MergeDetail(previous, result.message, result.ok);

            db.Exec(@"UPDATE dbo.BS_BioSyncLog
   SET Success_Count = @ok, Fail_Count = @fail, End_Time = GETDATE(), Detail = @detail
 WHERE Log_ID = @id",
                SqlSession.P("@ok", success),
                SqlSession.P("@fail", fail),
                SqlSession.P("@detail", detail),
                SqlSession.P("@id", logId));

            if (result.ok)
            {
                db.Exec("UPDATE dbo.ST_MOC SET Download_Status = 1, Download_Time = GETDATE() WHERE MOC_No = @no",
                    SqlSession.P("@no", mocNo));
            }

            MocLock.Release(db, mocNo);
        }

        /// <summary>把 "1,2,3" 拆成 ID 列表，去掉空白项。空值返回空列表，表示整台全量。</summary>
        private static List<string> SplitIds(string ids)
        {
            if (string.IsNullOrWhiteSpace(ids)) return new List<string>();
            return ids.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// 按报文长度分批，每条不超过 200 字符（CS 用 240）。服务端把偏移 8 之后的字节整体当 IDS，
        /// 一次塞几千个 ID 容易超出接收缓冲被截断，分批还能让每批都有明确的回包。
        /// </summary>
        private static IEnumerable<string> ChunkIds(IReadOnlyList<string> ids)
        {
            var buffer = new List<string>();
            var length = 0;
            foreach (var id in ids)
            {
                if (buffer.Count > 0 && length + id.Length + 1 > 200)
                {
                    yield return string.Join(",", buffer);
                    buffer.Clear();
                    length = 0;
                }
                buffer.Add(id);
                length += id.Length + 1;
            }
            if (buffer.Count > 0) yield return string.Join(",", buffer);
        }

        /// <summary>把执行结果并入受理时写的 Detail，保留跳过名单，便于事后核对“为什么少了人”。</summary>
        private static string MergeDetail(string previous, string message, bool ok)
        {
            try
            {
                var document = JObject.Parse(previous);
                var buffer = new StringBuilder();
                buffer.Append('{');
                buffer.Append("\"skipped\":").Append(document["skipped"] == null ? "[]" : document["skipped"].ToString(Formatting.None));
                buffer.Append(",\"result\":").Append(JsonConvert.SerializeObject(message));
                buffer.Append(",\"ok\":").Append(ok ? "true" : "false");
                buffer.Append('}');
                return buffer.ToString();
            }
            catch
            {
                return JsonConvert.SerializeObject(new { message, ok });
            }
        }
    }

    /// <summary>设备已被另一个批次占用（文档 V1306，返回 40405）。</summary>
    public sealed class BioBusyException : Exception
    {
        public BioBusyException() : base("该终端有进行中的批次，请等待完成后再试")
        {
        }

        public BioBusyException(string message) : base(message)
        {
        }
    }
}
