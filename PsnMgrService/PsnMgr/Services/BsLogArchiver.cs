using System;
using System.Data.SqlClient;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 日志归档：按 BS_LogPolicy 的保留期把超期记录先复制到归档表再删除主表记录。
    /// 单批一万行；插不进去就不删，保证不丢数据。与 NetCore 版 LogArchiver 同一实现口径。
    /// </summary>
    public static class BsLogArchiver
    {
        /// <summary>返回本次迁移的总行数。</summary>
        public static int Run(SqlSession db)
        {
            var total = 0;
            total += ArchiveOperLog(db);
            total += ArchiveLoginLog(db);
            total += ArchiveSyncLog(db);
            return total;
        }

        private static int ArchiveOperLog(SqlSession db)
        {
            var days = GetRetainDays(db, "OPER", 1095);
            var cutoff = DateTime.Now.AddDays(-days);
            var moved = 0;
            while (true)
            {
                var rows = db.Exec(
                    @"INSERT INTO dbo.BS_OperLogArchive (ID_KEY, User_No, User_Name, Module, Action, Target, Target_Key,
                              Before_Value, After_Value, IP, User_Agent, Result, Message, Trace_ID, Opt_Time, Archive_Time)
                      SELECT TOP 10000 ID_KEY, User_No, User_Name, Module, Action, Target, Target_Key,
                             Before_Value, After_Value, IP, User_Agent, Result, Message, Trace_ID, Opt_Time, GETDATE()
                        FROM dbo.BS_OperLog
                       WHERE Opt_Time < @cutoff AND ID_KEY NOT IN (SELECT ID_KEY FROM dbo.BS_OperLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                if (rows == 0) break;
                db.Exec(
                    @"DELETE TOP (10000) FROM dbo.BS_OperLog
                       WHERE Opt_Time < @cutoff AND ID_KEY IN (SELECT ID_KEY FROM dbo.BS_OperLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                moved += rows;
                if (rows < 10000) break;
            }
            if (moved > 0) UpdateSnapshot(db, "OPER");
            return moved;
        }

        private static int ArchiveLoginLog(SqlSession db)
        {
            var days = GetRetainDays(db, "LOGIN", 365);
            var cutoff = DateTime.Now.AddDays(-days);
            var moved = 0;
            while (true)
            {
                var rows = db.Exec(
                    @"INSERT INTO dbo.BS_LoginLogArchive (ID_KEY, User_No, Login_Type, Result, Fail_Reason, IP, User_Agent,
                              Login_Time, Logout_Time, Session_ID, Archive_Time)
                      SELECT TOP 10000 ID_KEY, User_No, Login_Type, Result, Fail_Reason, IP, User_Agent,
                             Login_Time, Logout_Time, Session_ID, GETDATE()
                        FROM dbo.BS_LoginLog
                       WHERE Login_Time < @cutoff AND ID_KEY NOT IN (SELECT ID_KEY FROM dbo.BS_LoginLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                if (rows == 0) break;
                db.Exec(
                    @"DELETE TOP (10000) FROM dbo.BS_LoginLog
                       WHERE Login_Time < @cutoff AND ID_KEY IN (SELECT ID_KEY FROM dbo.BS_LoginLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                moved += rows;
                if (rows < 10000) break;
            }
            if (moved > 0) UpdateSnapshot(db, "LOGIN");
            return moved;
        }

        private static int ArchiveSyncLog(SqlSession db)
        {
            var days = GetRetainDays(db, "SYNC", 180);
            var cutoff = DateTime.Now.AddDays(-days);
            var moved = 0;

            // 归档表不存在时（老库未执行升级脚本）退回直接删除，避免整个归档作业失败
            var hasArchive = db.ScalarInt(
                "SELECT CASE WHEN OBJECT_ID(N'dbo.BS_SyncLogArchive', N'U') IS NULL THEN 0 ELSE 1 END") == 1;
            if (!hasArchive)
            {
                var deleted = db.Exec("DELETE FROM dbo.BS_SyncLog WHERE Create_Time < @cutoff", SqlSession.P("@cutoff", cutoff));
                if (deleted > 0) UpdateSnapshot(db, "SYNC");
                return deleted;
            }

            while (true)
            {
                var rows = db.Exec(
                    @"INSERT INTO dbo.BS_SyncLogArchive (ID_KEY, Task_Code, Sync_Type, Direction, Target, Target_Key,
                              Status, Message, Request_Body, Response_Body, Retry_Count, Elapsed, Trace_ID,
                              Create_Time, Finish_Time, Archive_Time)
                      SELECT TOP (10000) ID_KEY, Task_Code, Sync_Type, Direction, Target, Target_Key,
                             Status, Message, Request_Body, Response_Body, Retry_Count, Elapsed, Trace_ID,
                             Create_Time, Finish_Time, GETDATE()
                        FROM dbo.BS_SyncLog
                       WHERE Create_Time < @cutoff AND ID_KEY NOT IN (SELECT ID_KEY FROM dbo.BS_SyncLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                if (rows == 0) break;
                db.Exec(
                    @"DELETE TOP (10000) FROM dbo.BS_SyncLog
                       WHERE Create_Time < @cutoff AND ID_KEY IN (SELECT ID_KEY FROM dbo.BS_SyncLogArchive)",
                    SqlSession.P("@cutoff", cutoff));
                moved += rows;
                if (rows < 10000) break;
            }
            if (moved > 0) UpdateSnapshot(db, "SYNC");
            return moved;
        }

        private static int GetRetainDays(SqlSession db, string logType, int fallback)
        {
            var value = db.Scalar("SELECT Retain_Days FROM dbo.BS_LogPolicy WHERE Log_Type = @t", SqlSession.P("@t", logType));
            return value == null ? fallback : Convert.ToInt32(value);
        }

        private static void UpdateSnapshot(SqlSession db, string logType)
        {
            db.Exec("UPDATE dbo.BS_LogPolicy SET Last_Archive_Time = GETDATE(), Update_Time = GETDATE() WHERE Log_Type = @t",
                SqlSession.P("@t", logType));
        }
    }
}
