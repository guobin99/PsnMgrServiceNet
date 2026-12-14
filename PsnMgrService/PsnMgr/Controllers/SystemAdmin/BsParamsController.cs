using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Http;
using Newtonsoft.Json;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 系统参数：九类作用域的参数查询、保存、恢复默认、备份、导入导出。
    /// CS 作用域只允许改值，不允许新增或删除参数行；BS 作用域写入 BS_SysConfig。
    /// </summary>
    [RoutePrefix("api/system/params")]
    public class BsParamsController : ApiController
    {
        /* ---------------- 查询 ---------------- */

        /// <summary>GET api/system/params</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:param:view")]
        public IHttpActionResult List(string scope = null, string groupName = null, string keyword = null)
        {
            var def = ConfigScopes.Find(scope);
            if (def == null) return BsApi.BadRequest("未知的参数作用域");

            ScopeLoadResult loaded;
            using (var db = SqlAccess.Open())
            {
                loaded = LoadScope(db, def);
            }
            var items = loaded.Items;

            if (!string.IsNullOrWhiteSpace(groupName))
                items = items.Where(i => string.Equals(i.groupName, groupName, StringComparison.Ordinal)).ToList();

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var key = keyword.Trim();
                items = items.Where(i =>
                    i.code.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0
                    || (i.name ?? string.Empty).IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            }

            var payload = new
            {
                scope = def.Scope,
                scopeName = def.Name,
                items = items.Select(i => new
                {
                    i.code,
                    i.name,
                    i.value,
                    i.defaultValue,
                    i.type,
                    i.options,
                    i.minValue,
                    i.maxValue,
                    i.groupName,
                    i.restartRequired,
                    i.readOnly,
                    i.remark,
                    i.updatedTime,
                    modified = !string.IsNullOrEmpty(i.defaultValue) && !string.Equals(i.value, i.defaultValue, StringComparison.Ordinal)
                }).ToList(),
                warning = loaded.Warning
            };
            return BsApi.Ok(payload);
        }

        /// <summary>GET api/system/params/groups：左栏作用域与分组树。</summary>
        [HttpGet]
        [Route("groups")]
        [BsRequire("system:param:view")]
        public IHttpActionResult Groups()
        {
            var nodes = new List<ParamScopeNodeDto>();
            using (var db = SqlAccess.Open())
            {
                foreach (var def in ConfigScopes.List)
                {
                    var loaded = LoadScope(db, def);
                    var groups = loaded.Items
                        .GroupBy(i => string.IsNullOrWhiteSpace(i.groupName) ? "未分组" : i.groupName)
                        .OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new ParamGroupNodeDto { groupName = g.Key, count = g.Count() })
                        .ToList();
                    nodes.Add(new ParamScopeNodeDto { scope = def.Scope, scopeName = def.Name, groups = groups });
                }
            }
            return BsApi.Ok(nodes);
        }

        /* ---------------- 保存 ---------------- */

        /// <summary>PUT api/system/params：逐行条件更新，实现乐观并发。</summary>
        [HttpPut]
        [Route("")]
        [BsRequire("system:param:update")]
        public IHttpActionResult Save([FromBody] ParamSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var def = ConfigScopes.Find(request.Scope);
            if (def == null) return BsApi.BadRequest("未知的参数作用域");
            if (request.Items.Count == 0) return BsApi.BadRequest("没有需要保存的参数");

            using (var db = SqlAccess.Open())
            {
                if (SysConfigStore.IsMaintenanceMode(db) && !def.IsBsConfig)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40904", "系统处于维护模式，暂停参数修改");

                var loaded = LoadScope(db, def);
                var map = loaded.Items.ToDictionary(i => i.code, StringComparer.OrdinalIgnoreCase);

                var errors = new List<string>();
                var pending = new List<PendingChange>();

                foreach (var row in request.Items)
                {
                    var code = (row.ParamCode ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    ParamItemDto item;
                    if (!map.TryGetValue(code, out item))
                    {
                        errors.Add("参数 " + code + " 不存在于作用域 " + def.Scope);
                        continue;
                    }
                    if (item.readOnly)
                    {
                        errors.Add("参数 " + code + " 为只读，不允许修改");
                        continue;
                    }
                    var newValue = (row.Value ?? string.Empty).Trim();
                    var current = item.value ?? string.Empty;
                    if (!string.IsNullOrEmpty(row.OldValue) && !string.Equals(row.OldValue, current, StringComparison.Ordinal))
                    {
                        return BsApi.Fail(HttpStatusCode.Conflict, "40903", "参数 " + code + " 已被其他用户修改，请刷新后重试");
                    }
                    if (string.Equals(current, newValue, StringComparison.Ordinal)) continue;

                    var error = ParamRules.Validate(code, newValue, item.type, item.options, item.minValue, item.maxValue);
                    if (error != null)
                    {
                        errors.Add(error);
                        continue;
                    }
                    pending.Add(new PendingChange { Item = item, OldValue = current, NewValue = newValue });
                }

                if (errors.Count > 0)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40002", string.Join("；", errors.Take(5)));

                // 跨参数校验：清理日期不得晚于结算日期
                var crossError = CheckCrossRules(map, pending);
                if (crossError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40002", crossError);

                var needRestart = new List<string>();
                var savedCount = 0;
                db.Begin();
                try
                {
                    foreach (var change in pending)
                    {
                        var affected = UpdateValue(db, def, change.Item.code, change.NewValue, change.OldValue);
                        if (affected == 0)
                        {
                            db.Rollback();
                            return BsApi.Fail(HttpStatusCode.Conflict, "40903", "参数 " + change.Item.code + " 已被其他用户修改，请刷新后重试");
                        }
                        if (change.Item.restartRequired) needRestart.Add(change.Item.code);
                        savedCount++;
                    }

                    var version = SysConfigStore.BumpConfigVersion(db);
                    db.Commit();

                    ConfigAudit.Write("param", "update", "param", def.Scope,
                        pending.ToDictionary(p => p.Item.code, p => p.OldValue),
                        pending.ToDictionary(p => p.Item.code, p => p.NewValue));

                    var message = needRestart.Count > 0
                        ? "已保存；以下参数需要重启相关服务后生效：" + string.Join("、", needRestart)
                        : "已保存；CS 端需重新进入子系统或重启后生效";
                    return BsApi.Ok(new
                    {
                        savedCount,
                        skippedCount = request.Items.Count - savedCount,
                        needRestart,
                        version,
                        warning = loaded.Warning
                    }, message);
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>POST api/system/params/reset：按元数据默认值恢复。</summary>
        [HttpPost]
        [Route("reset")]
        [BsRequire("system:param:restore")]
        public IHttpActionResult Reset([FromBody] ParamResetRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var def = ConfigScopes.Find(request.Scope);
            if (def == null) return BsApi.BadRequest("未知的参数作用域");

            using (var db = SqlAccess.Open())
            {
                var loaded = LoadScope(db, def);
                var items = loaded.Items;
                var codes = request.Codes.Count > 0 ? request.Codes : items.Select(i => i.code).ToList();

                var changed = new List<PendingChange>();
                var skipped = new List<string>();
                foreach (var code in codes)
                {
                    var item = items.FirstOrDefault(i => string.Equals(i.code, code, StringComparison.OrdinalIgnoreCase));
                    if (item == null) { skipped.Add(code); continue; }
                    if (string.IsNullOrEmpty(item.defaultValue)) { skipped.Add(code); continue; }
                    if (string.Equals(item.value, item.defaultValue, StringComparison.Ordinal)) continue;
                    changed.Add(new PendingChange { Item = item, OldValue = item.value ?? string.Empty, NewValue = item.defaultValue });
                }

                if (changed.Count == 0)
                    return BsApi.Ok(new { changedCount = 0, skippedCount = skipped.Count, needRestart = new List<string>() }, "没有需要恢复的参数");

                var needRestart = changed.Where(c => c.Item.restartRequired).Select(c => c.Item.code).ToList();
                db.Begin();
                try
                {
                    foreach (var change in changed)
                        UpdateValue(db, def, change.Item.code, change.NewValue, change.OldValue);
                    var version = SysConfigStore.BumpConfigVersion(db);
                    db.Commit();
                    ConfigAudit.Write("param", "reset", def.Scope, null,
                        changed.ToDictionary(c => c.Item.code, c => c.OldValue),
                        changed.ToDictionary(c => c.Item.code, c => c.NewValue));
                    return BsApi.Ok(new { changedCount = changed.Count, skippedCount = skipped.Count, needRestart, version },
                        "已恢复 " + changed.Count + " 项，跳过 " + skipped.Count + " 项");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /* ---------------- 备份 ---------------- */

        /// <summary>GET api/system/params/backups</summary>
        [HttpGet]
        [Route("backups")]
        [BsRequire("system:param:view")]
        public IHttpActionResult BackupList(string scope = null)
        {
            using (var db = SqlAccess.Open())
            {
                var rows = string.IsNullOrWhiteSpace(scope)
                    ? db.Query<ParamBackupDto>(
                        @"SELECT Backup_ID AS backupId, Scope AS scope, Backup_Name AS backupName, Item_Count AS itemCount,
                                 Hash AS hash, Create_User AS createUser, Create_Time AS createTime, Remark AS remark
                            FROM dbo.BS_ParamBackup ORDER BY Backup_ID DESC")
                    : db.Query<ParamBackupDto>(
                        @"SELECT Backup_ID AS backupId, Scope AS scope, Backup_Name AS backupName, Item_Count AS itemCount,
                                 Hash AS hash, Create_User AS createUser, Create_Time AS createTime, Remark AS remark
                            FROM dbo.BS_ParamBackup WHERE Scope = @scope ORDER BY Backup_ID DESC",
                        SqlSession.P("@scope", scope.Trim().ToUpperInvariant()));
                return BsApi.Ok(rows);
            }
        }

        /// <summary>POST api/system/params/backups：生成全作用域快照。</summary>
        [HttpPost]
        [Route("backups")]
        [BsRequire("system:param:backup")]
        public IHttpActionResult BackupCreate([FromBody] ParamBackupRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var def = ConfigScopes.Find(request.Scope);
            if (def == null) return BsApi.BadRequest("未知的参数作用域");

            using (var db = SqlAccess.Open())
            {
                var loaded = LoadScope(db, def);
                var snapshot = loaded.Items.Select(i => new ParamSnapshotItem { code = i.code, name = i.name, value = i.value }).ToList();
                var json = JsonConvert.SerializeObject(snapshot);
                var hash = ToHex(Sha256(json));
                var name = string.IsNullOrWhiteSpace(request.Name)
                    ? def.Scope + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                    : request.Name.Trim();

                db.Exec(
                    @"INSERT INTO dbo.BS_ParamBackup (Scope, Backup_Name, Snapshot_Json, Item_Count, Hash, Create_User, Remark)
                      VALUES (@scope, @name, @json, @count, @hash, @user, @remark)",
                    SqlSession.P("@scope", def.Scope), SqlSession.P("@name", name), SqlSession.P("@json", json),
                    SqlSession.P("@count", snapshot.Count), SqlSession.P("@hash", hash),
                    SqlSession.P("@user", BsIdentity.CurrentUserNo()), SqlSession.P("@remark", request.Remark));

                var id = Convert.ToInt32(db.Scalar("SELECT MAX(Backup_ID) FROM dbo.BS_ParamBackup"));
                ConfigAudit.Write("param", "backup", def.Scope, null, null, new { backupId = id, itemCount = snapshot.Count });
                return BsApi.Ok(new { backupId = id, itemCount = snapshot.Count, hash }, "备份已完成");
            }
        }

        /// <summary>POST api/system/params/backups/{id}/restore</summary>
        [HttpPost]
        [Route("backups/{id:int}/restore")]
        [BsRequire("system:param:restore")]
        public IHttpActionResult BackupRestore(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<ParamBackupSnapshotRow>(
                    "SELECT Backup_ID AS backupId, Scope AS scope, Snapshot_Json AS snapshotJson FROM dbo.BS_ParamBackup WHERE Backup_ID = @id",
                    SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("备份不存在");

                var def = ConfigScopes.Find(row.scope);
                if (def == null) return BsApi.BadRequest("备份的作用域无效");

                var snapshot = string.IsNullOrWhiteSpace(row.snapshotJson)
                    ? new List<ParamSnapshotItem>()
                    : JsonConvert.DeserializeObject<List<ParamSnapshotItem>>(row.snapshotJson) ?? new List<ParamSnapshotItem>();
                var loaded = LoadScope(db, def);
                var map = loaded.Items.ToDictionary(i => i.code, StringComparer.OrdinalIgnoreCase);

                var changed = new List<PendingChange>();
                foreach (var entry in snapshot)
                {
                    if (entry.code == null || entry.value == null) continue;
                    ParamItemDto item;
                    if (!map.TryGetValue(entry.code, out item)) continue;
                    if (string.Equals(item.value, entry.value, StringComparison.Ordinal)) continue;
                    var error = ParamRules.Validate(item.code, entry.value, item.type, item.options, item.minValue, item.maxValue);
                    if (error != null) continue;
                    changed.Add(new PendingChange { Item = item, OldValue = item.value ?? string.Empty, NewValue = entry.value });
                }

                db.Begin();
                try
                {
                    foreach (var change in changed)
                        UpdateValue(db, def, change.Item.code, change.NewValue, change.OldValue);
                    var version = SysConfigStore.BumpConfigVersion(db);
                    db.Commit();
                    ConfigAudit.Write("param", "restoreBackup", def.Scope, null, null, new { backupId = id, changedCount = changed.Count });
                    return BsApi.Ok(new { changedCount = changed.Count, version }, "已按备份恢复 " + changed.Count + " 项");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>DELETE api/system/params/backups/{id}</summary>
        [HttpDelete]
        [Route("backups/{id:int}")]
        [BsRequire("system:param:backup")]
        public IHttpActionResult BackupDelete(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var affected = db.Exec("DELETE FROM dbo.BS_ParamBackup WHERE Backup_ID = @id", SqlSession.P("@id", id));
                if (affected == 0) return BsApi.NotFound("备份不存在");
                ConfigAudit.Write("param", "deleteBackup", null, null, null, new { backupId = id });
                return BsApi.Ok(new { backupId = id });
            }
        }

        /* ---------------- 导入导出 ---------------- */

        /// <summary>POST api/system/params/import/preview：差异预演，不写库。</summary>
        [HttpPost]
        [Route("import/preview")]
        [BsRequire("system:param:import")]
        public IHttpActionResult ImportPreview([FromBody] ParamImportRequest request)
        {
            string error;
            var plan = BuildImportPlan(request, out error);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(plan);
        }

        /// <summary>POST api/system/params/import：事务内应用差异。</summary>
        [HttpPost]
        [Route("import")]
        [BsRequire("system:param:import")]
        public IHttpActionResult Import([FromBody] ParamImportRequest request)
        {
            string error;
            var plan = BuildImportPlan(request, out error);
            if (error != null) return BsApi.BadRequest(error);
            if (plan == null) return BsApi.BadRequest("导入数据无效");
            if (plan.conflicts.Count > 0)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40003", "存在冲突项，请先处理：" + string.Join("；", plan.conflicts.Take(5)));

            var def = ConfigScopes.Find(request.Scope);
            using (var db = SqlAccess.Open())
            {
                db.Begin();
                try
                {
                    var saved = 0;
                    foreach (var change in plan.changes)
                    {
                        if (change.isNew)
                        {
                            db.Exec(
                                "INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Update_User) VALUES (@s, @c, @n, 'string', NULL, N'导入', @u)",
                                SqlSession.P("@s", def.Scope), SqlSession.P("@c", change.code), SqlSession.P("@n", change.code),
                                SqlSession.P("@u", BsIdentity.CurrentUserNo()));
                            db.Exec("INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark, Update_Time) VALUES (@k, @v, N'参数导入', GETDATE())",
                                SqlSession.P("@k", change.code), SqlSession.P("@v", change.value));
                        }
                        else
                        {
                            var affected = UpdateValue(db, def, change.code, change.value, change.oldValue ?? string.Empty);
                            if (affected == 0)
                            {
                                db.Rollback();
                                return BsApi.Fail(HttpStatusCode.Conflict, "40903", "参数 " + change.code + " 已被其他用户修改，请重新预演");
                            }
                        }
                        saved++;
                    }
                    var version = SysConfigStore.BumpConfigVersion(db);
                    db.Commit();
                    ConfigAudit.Write("param", "import", def.Scope, null, null, new { savedCount = saved, version });
                    return BsApi.Ok(new { savedCount = saved, skippedCount = plan.unchanged.Count, version }, "已导入 " + saved + " 项");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>GET api/system/params/export：导出当前作用域 JSON 快照。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("system:param:export")]
        public IHttpActionResult Export(string scope = null)
        {
            var def = ConfigScopes.Find(scope);
            if (def == null) return BsApi.BadRequest("未知的参数作用域");
            using (var db = SqlAccess.Open())
            {
                var loaded = LoadScope(db, def);
                var snapshot = loaded.Items.Select(i => new { i.code, i.name, i.value, i.type }).ToList();
                var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
                ConfigAudit.Write("param", "export", def.Scope, null, null, new { itemCount = snapshot.Count });
                return BsApi.Ok(new
                {
                    fileName = def.Scope + "-params-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".json",
                    content = json,
                    itemCount = snapshot.Count
                });
            }
        }

        /* ---------------- 内部实现 ---------------- */

        public sealed class ParamBackupSnapshotRow
        {
            public int backupId { get; set; }
            public string scope { get; set; }
            public string snapshotJson { get; set; }
        }

        public sealed class ImportChange
        {
            public string code { get; set; }
            public string value { get; set; }
            public string oldValue { get; set; }
            public bool isNew { get; set; }

            public ImportChange()
            {
                code = string.Empty;
            }
        }

        public sealed class ImportPlan
        {
            public List<ImportChange> changes { get; set; }
            public List<string> unchanged { get; set; }
            public List<string> conflicts { get; set; }

            public ImportPlan()
            {
                changes = new List<ImportChange>();
                unchanged = new List<string>();
                conflicts = new List<string>();
            }

            public int newCount
            {
                get { return changes.Count(c => c.isNew); }
            }

            public int modifiedCount
            {
                get { return changes.Count(c => !c.isNew); }
            }
        }

        private sealed class PendingChange
        {
            public ParamItemDto Item { get; set; }
            public string OldValue { get; set; }
            public string NewValue { get; set; }
        }

        private sealed class ScopeLoadResult
        {
            public List<ParamItemDto> Items { get; set; }
            public string Warning { get; set; }

            public ScopeLoadResult()
            {
                Items = new List<ParamItemDto>();
            }
        }

        /// <summary>按作用域加载参数值并与元数据合并。</summary>
        private static ScopeLoadResult LoadScope(SqlSession db, ConfigScopes.ScopeDef def)
        {
            var result = new ScopeLoadResult();
            var metas = db.Query<ParamItemDto>(
                @"SELECT Param_Code AS code, Param_Name AS name, Param_Type AS type, Param_Options AS options,
                         Default_Value AS defaultValue, Min_Value AS minValue, Max_Value AS maxValue,
                         Group_Name AS groupName, Is_ReadOnly AS readOnly, Restart_Required AS restartRequired,
                         Remark AS remark, Update_Time AS updatedTime
                    FROM dbo.BS_ParamMeta WHERE Scope = @scope",
                SqlSession.P("@scope", def.Scope));

            var metaMap = metas.ToDictionary(m => m.code, StringComparer.OrdinalIgnoreCase);
            var items = new List<ParamItemDto>();

            if (def.IsBsConfig)
            {
                var rows = db.Query<ParamItemDto>(
                    @"SELECT m.Param_Code AS code, m.Param_Name AS name, ISNULL(c.Config_Value, '') AS value
                        FROM dbo.BS_ParamMeta m
                        LEFT JOIN dbo.BS_SysConfig c ON c.Config_Key = m.Param_Code
                       WHERE m.Scope = 'BS'
                       ORDER BY m.Param_Code");
                foreach (var row in rows)
                {
                    ParamItemDto meta;
                    if (metaMap.TryGetValue(row.code, out meta))
                    {
                        Merge(meta, row.value, null);
                        items.Add(meta);
                    }
                    else
                    {
                        row.type = "string";
                        items.Add(row);
                    }
                }
                result.Items = items.OrderBy(i => i.code, StringComparer.Ordinal).ToList();
                return result;
            }

            var tableExists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END",
                SqlSession.P("@t", def.Table));
            if (tableExists == 0)
            {
                result.Warning = "当前数据库不存在参数表 " + def.Table + "，该作用域参数暂不可维护";
                return result;
            }

            var sql = "SELECT Param_Code AS code, Param_Name AS name, Param_Value AS value FROM " + def.Table;
            if (!string.IsNullOrEmpty(def.CodeFilter))
                sql += " WHERE Param_Code LIKE @filter";
            sql += " ORDER BY Param_Code";

            var rows2 = string.IsNullOrEmpty(def.CodeFilter)
                ? db.Query<ParamItemDto>(sql)
                : db.Query<ParamItemDto>(sql, SqlSession.P("@filter", def.CodeFilter + "%"));

            foreach (var row in rows2)
            {
                ParamItemDto meta;
                if (metaMap.TryGetValue(row.code, out meta))
                {
                    Merge(meta, row.value, row.name);
                    items.Add(meta);
                }
                else
                {
                    row.type = GuessType(row.value);
                    var codeName = ResolveCodeName(row.code);
                    if (!string.IsNullOrWhiteSpace(codeName))
                    {
                        row.name = codeName;
                        row.groupName = "授权与注册";
                    }
                    else
                    {
                        row.groupName = "未分组";
                    }
                    items.Add(row);
                }
            }
            result.Items = items;
            return result;
        }

        private static void Merge(ParamItemDto meta, string value, string nameFromTable)
        {
            meta.value = value ?? string.Empty;
            if (string.IsNullOrWhiteSpace(meta.name) && !string.IsNullOrWhiteSpace(nameFromTable)) meta.name = nameFromTable;
            if (string.IsNullOrWhiteSpace(meta.name)) meta.name = ResolveCodeName(meta.code);
            if (string.IsNullOrWhiteSpace(meta.name)) meta.name = meta.code;
        }

        /// <summary>
        /// 「子系统代码+CODE」类注册码参数的兜底命名：以 _CODE 结尾时显示「XX注册码」。
        /// 例如 KQ_CODE -> KQ子系统注册码、MJ_CODE -> MJ子系统注册码。
        /// </summary>
        private static string ResolveCodeName(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || !code.EndsWith("_CODE", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            var prefix = code.Substring(0, code.Length - 5);
            if (prefix.Length == 0) return string.Empty;
            var def = ConfigScopes.Find(prefix);
            var subName = def == null || string.IsNullOrWhiteSpace(def.Name) ? prefix : def.Name;
            return subName + "注册码";
        }

        /// <summary>无元数据的参数按值形态推断类型，仅用于展示控件选择。</summary>
        private static string GuessType(string value)
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0) return "string";
            if (text == "0" || text == "1") return "bool";
            long integer;
            if (long.TryParse(text, out integer)) return "int";
            decimal number;
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out number)) return "decimal";
            DateTime date;
            if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return "date";
            return "string";
        }

        /// <summary>条件更新：CS 作用域同时匹配旧值（乐观并发），BS 作用域写 BS_SysConfig。</summary>
        private static int UpdateValue(SqlSession db, ConfigScopes.ScopeDef def, string code, string newValue, string oldValue)
        {
            if (def.IsBsConfig)
            {
                var affected = db.Exec(
                    "UPDATE dbo.BS_SysConfig SET Config_Value = @v, Update_Time = GETDATE() WHERE Config_Key = @k AND ISNULL(Config_Value, '') = @old",
                    SqlSession.P("@v", newValue), SqlSession.P("@k", code), SqlSession.P("@old", oldValue));
                if (affected > 0) return affected;
                var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SysConfig WHERE Config_Key = @k", SqlSession.P("@k", code));
                if (exists == 0)
                {
                    db.Exec("INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark, Update_Time) VALUES (@k, @v, N'BS参数', GETDATE())",
                        SqlSession.P("@k", code), SqlSession.P("@v", newValue));
                    return 1;
                }
                return 0;
            }

            return db.Exec(
                "UPDATE " + def.Table + " SET Param_Value = @v WHERE Param_Code = @c AND ISNULL(Param_Value, '') = @old",
                SqlSession.P("@v", newValue), SqlSession.P("@c", code), SqlSession.P("@old", oldValue));
        }

        /// <summary>跨参数校验：ClearDate 不得晚于 SettleDate。</summary>
        private static string CheckCrossRules(Dictionary<string, ParamItemDto> map, List<PendingChange> pending)
        {
            Func<string, string> valueOf = code =>
            {
                var change = pending.FirstOrDefault(p => string.Equals(p.Item.code, code, StringComparison.OrdinalIgnoreCase));
                if (change != null) return change.NewValue;
                ParamItemDto item;
                return map.TryGetValue(code, out item) ? item.value : null;
            };

            var settle = valueOf("SettleDate");
            var clear = valueOf("ClearDate");
            DateTime settleDate;
            DateTime clearDate;
            if (DateTime.TryParse(settle, out settleDate) && DateTime.TryParse(clear, out clearDate)
                && clearDate.Date > settleDate.Date)
            {
                return "清理日期不得晚于结算日期";
            }
            return null;
        }

        private ImportPlan BuildImportPlan(ParamImportRequest request, out string error)
        {
            error = null;
            if (request == null)
            {
                error = "请求体不能为空";
                return null;
            }
            var def = ConfigScopes.Find(request.Scope);
            if (def == null)
            {
                error = "未知的参数作用域";
                return null;
            }
            if (request.Items.Count == 0)
            {
                error = "导入内容为空";
                return null;
            }

            using (var db = SqlAccess.Open())
            {
                var loaded = LoadScope(db, def);
                var map = loaded.Items.ToDictionary(i => i.code, StringComparer.OrdinalIgnoreCase);
                var plan = new ImportPlan();

                foreach (var entry in request.Items)
                {
                    var code = (entry.code ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    var value = (entry.value ?? string.Empty).Trim();

                    ParamItemDto item;
                    if (!map.TryGetValue(code, out item))
                    {
                        if (!def.IsBsConfig)
                        {
                            plan.conflicts.Add(code + " 不存在（CS 作用域不允许新增参数编码）");
                            continue;
                        }
                        var stringError = ParamRules.Validate(code, value, "string", null, null, null);
                        if (stringError != null)
                        {
                            plan.conflicts.Add(stringError);
                            continue;
                        }
                        plan.changes.Add(new ImportChange { code = code, value = value, isNew = true });
                        continue;
                    }

                    var error2 = ParamRules.Validate(code, value, item.type, item.options, item.minValue, item.maxValue);
                    if (error2 != null) { plan.conflicts.Add(error2); continue; }
                    if (string.Equals(item.value, value, StringComparison.Ordinal)) { plan.unchanged.Add(code); continue; }
                    plan.changes.Add(new ImportChange { code = code, value = value, oldValue = item.value, isNew = false });
                }

                return plan;
            }
        }

        private static byte[] Sha256(string text)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) builder.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            return builder.ToString();
        }
    }
}
