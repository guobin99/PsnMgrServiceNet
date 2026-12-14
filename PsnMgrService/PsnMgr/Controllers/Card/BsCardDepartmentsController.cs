using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 部门档案：组织树、详情、新增、修改、停用/启用、排序与人员清单。
    /// 层级仍由 Dept_No 两位一级推导，ST_Department 的 BS_ 四列只做缓存与排序。
    /// </summary>
    [RoutePrefix("api/card/departments")]
    public class BsCardDepartmentsController : ApiController
    {
        /// <summary>GET api/card/departments/tree：扁平组织树，附带本部门与含下级在册人数。</summary>
        [HttpGet]
        [Route("tree")]
        [BsRequire("card:dept:view")]
        public IHttpActionResult Tree(bool includeDisabled = false, bool includeCount = true)
        {
            using (var db = SqlAccess.Open())
            {
                var sql = @"
SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Dept_Chief AS chief,
       Dept_Total AS personCount, Is_Del AS isDel, BS_Sort_No AS sortNo, BS_Dept_Type AS deptType,
       BS_Parent_ID AS parentIdCache, Dept_Duty AS duty, Add_Col1 AS addCol1, Add_Col2 AS addCol2, Remark AS remark
  FROM dbo.ST_Department";
                if (!includeDisabled) sql += " WHERE ISNULL(Is_Del, 0) = 0";
                sql += " ORDER BY ISNULL(BS_Sort_No, 2147483647), Dept_No";

                var rows = db.Query<CardDeptRow>(sql);

                var byNo = rows.Where(r => !string.IsNullOrWhiteSpace(r.deptNo))
                    .GroupBy(r => r.deptNo.Trim())
                    .ToDictionary(g => g.Key, g => g.First());

                foreach (var row in rows)
                {
                    var parentNo = BsOrg.GetParentNo(row.deptNo);
                    CardDeptRow parent;
                    row.parentId = parentNo != null && byNo.TryGetValue(parentNo, out parent) ? parent.deptId : (int?)null;
                    row.level = BsOrg.GetLevel(row.deptNo);
                }

                if (includeCount)
                {
                    var counts = db.Query<CardDeptCount>(@"
SELECT Dept_ID AS deptId, COUNT(1) AS cnt
  FROM dbo.ST_Person WHERE ISNULL(Is_Del, 0) = 0 GROUP BY Dept_ID");

                    foreach (var row in rows)
                    {
                        row.activeCount = 0;
                        row.activeDirect = 0;
                    }

                    // 每个部门只向自身与所有上级累加，避免自连接前缀匹配
                    var byId = new Dictionary<int, CardDeptRow>();
                    foreach (var row in rows)
                    {
                        if (!byId.ContainsKey(row.deptId)) byId[row.deptId] = row;
                    }

                    foreach (var pair in counts)
                    {
                        CardDeptRow target;
                        if (!byId.TryGetValue(pair.deptId, out target)) continue;

                        target.activeDirect += pair.cnt;
                        target.activeCount += pair.cnt;

                        foreach (var ancestorNo in BsOrg.GetAncestorNos(target.deptNo))
                        {
                            CardDeptRow ancestor;
                            if (byNo.TryGetValue(ancestorNo, out ancestor)) ancestor.activeCount += pair.cnt;
                        }
                    }
                }

                return BsApi.Ok(rows);
            }
        }

        /// <summary>GET api/card/departments/{id}：部门详情与统计。</summary>
        [HttpGet]
        [Route("{id:int}")]
        [BsRequire("card:dept:view")]
        public IHttpActionResult Detail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<CardDeptRow>(@"
SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Dept_Chief AS chief,
       Dept_Total AS personCount, Is_Del AS isDel, BS_Sort_No AS sortNo, BS_Dept_Type AS deptType,
       BS_Parent_ID AS parentIdCache, Dept_Duty AS duty, Add_Col1 AS addCol1, Add_Col2 AS addCol2,
       Remark AS remark, Dept_Telphone AS telphone, Create_Time AS createTime
  FROM dbo.ST_Department WHERE Dept_ID = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("部门不存在");

                var parentNo = BsOrg.GetParentNo(row.deptNo);
                if (parentNo != null)
                {
                    var parent = db.QuerySingle<CardDeptRow>(
                        "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName FROM dbo.ST_Department WHERE Dept_No = @no",
                        SqlSession.P("@no", parentNo));
                    if (parent != null)
                    {
                        row.parentId = parent.deptId;
                        row.parentNo = parent.deptNo;
                        row.parentName = parent.deptName;
                    }
                }
                row.level = BsOrg.GetLevel(row.deptNo);

                row.activeDirect = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Person WHERE Dept_ID = @id AND ISNULL(Is_Del, 0) = 0", SqlSession.P("@id", id));
                row.activeCount = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_Person p
  JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE ISNULL(p.Is_Del, 0) = 0 AND (d.Dept_No = @no OR d.Dept_No LIKE @like)",
                    SqlSession.P("@no", row.deptNo), SqlSession.P("@like", (row.deptNo ?? string.Empty) + "%"));
                row.childCount = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_Department
 WHERE ISNULL(Is_Del, 0) = 0 AND Dept_No LIKE @like AND LEN(Dept_No) = LEN(@no) + 2",
                    SqlSession.P("@like", (row.deptNo ?? string.Empty) + "%"), SqlSession.P("@no", row.deptNo ?? string.Empty));
                row.deletedCount = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Person WHERE Dept_ID = @id AND ISNULL(Is_Del, 0) = 1", SqlSession.P("@id", id));

                return BsApi.Ok(row);
            }
        }

        /// <summary>POST api/card/departments：新增部门，编号由存储过程或等价规则生成。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:dept:create")]
        public IHttpActionResult Create([FromBody] CardDeptSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = CardRules.Trim(request.DeptName);
            if (name.Length < 1 || name.Length > 30) return BsApi.BadRequest("部门名称必填，且不超过 30 个字符");

            using (var db = SqlAccess.Open())
            {
                string parentNo = null;
                if (request.ParentId.HasValue && request.ParentId.Value > 0)
                {
                    var parent = db.QuerySingle<CardDeptRow>(
                        "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Is_Del AS isDel FROM dbo.ST_Department WHERE Dept_ID = @id",
                        SqlSession.P("@id", request.ParentId.Value));
                    if (parent == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "上级部门不存在");
                    if (parent.isDel == true) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "上级部门已停用，不能新增下级");
                    parentNo = CardRules.Trim(parent.deptNo);
                }

                var deptNo = CardRules.Trim(request.DeptNo);
                if (deptNo.Length > 0)
                {
                    if (!CardRules.IsValidDeptNo(deptNo))
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "部门编号需为偶数长度且不小于 4 位");
                    if (parentNo != null && !deptNo.StartsWith(parentNo, StringComparison.Ordinal))
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "部门编号必须以父部门编号为前缀");
                    if (parentNo != null && deptNo.Length != parentNo.Length + 2)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "部门编号需比父部门编号多两位");
                    if (parentNo == null && deptNo.Length != 4)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "根部门编号必须为 4 位");
                }
                else
                {
                    string error;
                    deptNo = parentNo == null
                        ? CardDeptNo.NextRoot(db, out error)
                        : CardDeptNo.Next(db, parentNo, out error);
                    if (string.IsNullOrEmpty(deptNo))
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40005", error ?? "部门编号生成失败");
                }

                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Department WHERE Dept_No = @no", SqlSession.P("@no", deptNo)) > 0)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "部门编号 " + deptNo + " 已存在");

                if (ExistsSiblingName(db, parentNo, name, null))
                    return BsApi.BadRequest("同级下已存在同名部门");

                db.Begin();
                try
                {
                    var deptId = CardDeptNo.NextDeptId(db);
                    db.Exec(@"
INSERT INTO dbo.ST_Department
    (Dept_ID, Dept_No, Dept_Name, Dept_Chief, Dept_Total, Dept_Duty, Is_Del, Remark,
     Add_Col1, Add_Col2, BS_Parent_ID, BS_Level, BS_Sort_No, BS_Dept_Type, Create_Time)
VALUES
    (@id, @no, @name, @chief, 0, @duty, 0, @remark, @addCol1, @addCol2, @parentId, @level, @sortNo, @deptType, GETDATE())",
                        SqlSession.P("@id", deptId),
                        SqlSession.P("@no", deptNo),
                        SqlSession.P("@name", CardUtil.Cut(name, 30)),
                        SqlSession.P("@chief", CardUtil.Cut(request.Chief, 20)),
                        SqlSession.P("@duty", CardUtil.Cut(request.Duty, 40)),
                        SqlSession.P("@remark", CardUtil.Cut(request.Remark, 50)),
                        SqlSession.P("@addCol1", CardUtil.Cut(request.AddCol1, 20)),
                        SqlSession.P("@addCol2", CardUtil.Cut(request.AddCol2, 20)),
                        SqlSession.P("@parentId", request.ParentId),
                        SqlSession.P("@level", BsOrg.GetLevel(deptNo)),
                        SqlSession.P("@sortNo", request.SortNo),
                        SqlSession.P("@deptType", CardUtil.Cut(request.DeptType, 20)));

                    db.Commit();
                    BsAudit.Log("card-dept", "create", "department", deptId.ToString(CultureInfo.InvariantCulture),
                        null, new { deptNo, name, parentId = request.ParentId });
                    return BsApi.Ok(new { deptId, deptNo, deptName = name });
                }
                catch (Exception)
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>PUT api/card/departments/{id}：修改部门，编号不可变。</summary>
        [HttpPut]
        [Route("{id:int}")]
        [BsRequire("card:dept:update")]
        public IHttpActionResult Update(int id, [FromBody] CardDeptSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = db.QuerySingle<CardDeptRow>(
                    "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Dept_Chief AS chief, Dept_Duty AS duty, " +
                    "Remark AS remark, Add_Col1 AS addCol1, Add_Col2 AS addCol2, BS_Sort_No AS sortNo, BS_Dept_Type AS deptType, Is_Del AS isDel " +
                    "FROM dbo.ST_Department WHERE Dept_ID = @id", SqlSession.P("@id", id));
                if (current == null) return BsApi.NotFound("部门不存在");

                var name = CardRules.Trim(request.DeptName);
                if (name.Length < 1 || name.Length > 30) return BsApi.BadRequest("部门名称必填，且不超过 30 个字符");

                var parentNo = BsOrg.GetParentNo(current.deptNo);
                if (!string.Equals(name, current.deptName, StringComparison.Ordinal) && ExistsSiblingName(db, parentNo, name, id))
                    return BsApi.BadRequest("同级下已存在同名部门");

                var sets = new List<string>();
                var parameters = new List<SqlParameter> { SqlSession.P("@id", id) };

                Action<string, string, string, string, int> add = (column, value, original, parameterName, maxLength) =>
                {
                    var text = CardUtil.Cut(value, maxLength);
                    if (string.Equals(text, (original ?? string.Empty).Trim(), StringComparison.Ordinal)) return;
                    sets.Add(column + " = " + parameterName);
                    parameters.Add(SqlSession.P(parameterName, text));
                };

                add("Dept_Name", name, current.deptName, "@name", 30);
                add("Dept_Chief", request.Chief, current.chief, "@chief", 20);
                add("Dept_Duty", request.Duty, current.duty, "@duty", 40);
                add("Remark", request.Remark, current.remark, "@remark", 50);
                add("Add_Col1", request.AddCol1, current.addCol1, "@addCol1", 20);
                add("Add_Col2", request.AddCol2, current.addCol2, "@addCol2", 20);
                add("BS_Dept_Type", request.DeptType, current.deptType, "@deptType", 20);

                if (request.SortNo != current.sortNo)
                {
                    sets.Add("BS_Sort_No = @sortNo");
                    parameters.Add(SqlSession.P("@sortNo", request.SortNo));
                }

                if (sets.Count == 0) return BsApi.Ok(new { deptId = id, changed = 0 }, "没有需要保存的修改");

                db.Exec("UPDATE dbo.ST_Department SET " + string.Join(", ", sets) + " WHERE Dept_ID = @id", parameters.ToArray());
                BsAudit.Log("card-dept", "update", "department", id.ToString(CultureInfo.InvariantCulture),
                    current, new { name, chief = request.Chief, sortNo = request.SortNo, deptType = request.DeptType });
                return BsApi.Ok(new { deptId = id, changed = sets.Count });
            }
        }

        /// <summary>PUT api/card/departments/{id}/status：停用或启用。</summary>
        [HttpPut]
        [Route("{id:int}/status")]
        [BsRequire("card:dept:delete")]
        public IHttpActionResult ChangeStatus(int id, [FromBody] CardDeptStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = db.QuerySingle<CardDeptRow>(
                    "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Is_Del AS isDel FROM dbo.ST_Department WHERE Dept_ID = @id",
                    SqlSession.P("@id", id));
                if (current == null) return BsApi.NotFound("部门不存在");

                var deptNo = current.deptNo ?? string.Empty;

                if (request.Disabled)
                {
                    if (current.isDel == true) return BsApi.StateConflict("部门已停用");

                    var childCount = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_Department
 WHERE ISNULL(Is_Del, 0) = 0 AND Dept_No LIKE @like AND LEN(Dept_No) = LEN(@no) + 2",
                        SqlSession.P("@like", deptNo + "%"), SqlSession.P("@no", deptNo));
                    var personCount = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_Person p
  JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE ISNULL(p.Is_Del, 0) = 0 AND (d.Dept_No = @no OR d.Dept_No LIKE @like)",
                        SqlSession.P("@no", deptNo), SqlSession.P("@like", deptNo + "%"));

                    if (childCount > 0 || personCount > 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40908",
                            "该部门下仍有 " + childCount + " 个未停用下级部门、" + personCount +
                            " 名在册人员，不能停用。停用还会清理该部门的授权记录。");

                    db.Exec("UPDATE dbo.ST_Department SET Is_Del = 1 WHERE Dept_ID = @id", SqlSession.P("@id", id));
                    BsAudit.Log("card-dept", "disable", "department", id.ToString(CultureInfo.InvariantCulture),
                        new { isDel = false }, new { isDel = true });
                    return BsApi.Ok(new { deptId = id, disabled = true });
                }

                if (current.isDel != true) return BsApi.StateConflict("部门当前为启用状态");
                var parentNo = BsOrg.GetParentNo(deptNo);
                if (parentNo != null)
                {
                    var parentDisabled = db.ScalarInt(
                        "SELECT COUNT(1) FROM dbo.ST_Department WHERE Dept_No = @no AND ISNULL(Is_Del, 0) = 1",
                        SqlSession.P("@no", parentNo));
                    if (parentDisabled > 0) return BsApi.BadRequest("上级部门已停用，请先启用上级部门");
                }

                db.Exec("UPDATE dbo.ST_Department SET Is_Del = 0 WHERE Dept_ID = @id", SqlSession.P("@id", id));
                BsAudit.Log("card-dept", "enable", "department", id.ToString(CultureInfo.InvariantCulture),
                    new { isDel = true }, new { isDel = false });
                return BsApi.Ok(new { deptId = id, disabled = false });
            }
        }

        /// <summary>PUT api/card/departments/sort：保存同级排序，不改变层级。</summary>
        [HttpPut]
        [Route("sort")]
        [BsRequire("card:dept:update")]
        public IHttpActionResult Sort([FromBody] CardDeptSortRequest request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0) return BsApi.BadRequest("请提供排序结果");
            using (var db = SqlAccess.Open())
            {
                db.Begin();
                try
                {
                    foreach (var item in request.Items)
                    {
                        db.Exec("UPDATE dbo.ST_Department SET BS_Sort_No = @sort WHERE Dept_ID = @id",
                            SqlSession.P("@sort", item.SortNo), SqlSession.P("@id", item.DeptId));
                    }
                    db.Commit();
                    BsAudit.Log("card-dept", "sort", "department", null, null, new { count = request.Items.Count });
                    return BsApi.Ok(new { changed = request.Items.Count });
                }
                catch (Exception)
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>GET api/card/departments/{id}/persons：部门人员清单。</summary>
        [HttpGet]
        [Route("{id:int}/persons")]
        [BsRequire("card:dept:view")]
        public IHttpActionResult Persons(int id, bool includeChildren = true, string keyword = null, int page = 1, int pageSize = 10)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 10);

            using (var db = SqlAccess.Open())
            {
                var dept = db.QuerySingle<CardDeptRow>(
                    "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName FROM dbo.ST_Department WHERE Dept_ID = @id",
                    SqlSession.P("@id", id));
                if (dept == null) return BsApi.NotFound("部门不存在");

                var where = "ISNULL(p.Is_Del, 0) = 0";
                var parameters = new List<SqlParameter>();
                if (includeChildren)
                {
                    where += " AND (d.Dept_No = @no OR d.Dept_No LIKE @like)";
                    parameters.Add(SqlSession.P("@no", dept.deptNo));
                    parameters.Add(SqlSession.P("@like", (dept.deptNo ?? string.Empty) + "%"));
                }
                else
                {
                    where += " AND p.Dept_ID = @id";
                    parameters.Add(SqlSession.P("@id", id));
                }
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where += " AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key)";
                    parameters.Add(SqlSession.P("@key", "%" + keyword.Trim() + "%"));
                }

                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person p LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID WHERE " + where,
                    parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                var select = @"SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
                                      d.Dept_Name AS deptName, p.Card_No AS cardNo, p.Person_Type AS personType,
                                      (SELECT TOP 1 Dict_Value FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_PERSONTYPE' AND Dict_Id = p.Person_Type) AS personTypeName,
                                      p.Is_Del AS isDel, p.update_time AS updateTime
                                 FROM dbo.ST_Person p
                                 LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
                                WHERE " + where;
                // 兼容 SQL Server 2008 R2：用 ROW_NUMBER 代替 OFFSET/FETCH，并按前端约定返回 { total, items }。
                var sql = @"SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.personNo) AS RowNum
    FROM (
" + select + @"
    ) q
) t
WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size
ORDER BY t.RowNum";

                return BsApi.Ok(new { total, items = db.Query<CardPersonBrief>(sql, parameters.ToArray()) });
            }
        }

        /// <summary>GET api/card/departments/export：导出部门台账 xlsx。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("card:dept:export")]
        public IHttpActionResult Export(int? deptId = null, bool includeChildren = true, bool includeDisabled = false)
        {
            using (var db = SqlAccess.Open())
            {
                List<string[]> table;
                try
                {
                    table = CardDeptExport.BuildLedger(db, deptId, includeChildren, includeDisabled);
                }
                catch (CardDeptExportException ex)
                {
                    return BsApi.BadRequest(ex.Message);
                }

                var bytes = CardXlsx.Build("部门台账", table, null);
                BsAudit.Log("card-dept", "export", "department", null, null,
                    new { total = table.Count - 1, deptId, includeChildren, includeDisabled });
                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "部门台账_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx"));
            }
        }

        private static bool ExistsSiblingName(SqlSession db, string parentNo, string name, int? excludeId)
        {
            var sql = "SELECT COUNT(1) FROM dbo.ST_Department WHERE Dept_Name = @name AND ISNULL(Is_Del, 0) = 0 AND Dept_ID <> @id";
            var parameters = new List<SqlParameter>
            {
                SqlSession.P("@name", name),
                SqlSession.P("@id", excludeId ?? 0),
            };
            if (string.IsNullOrEmpty(parentNo))
            {
                sql += " AND LEN(Dept_No) = 2";
            }
            else
            {
                sql += " AND LEN(Dept_No) = @len AND Dept_No LIKE @like";
                parameters.Add(SqlSession.P("@len", parentNo.Length + 2));
                parameters.Add(SqlSession.P("@like", parentNo + "%"));
            }
            return db.ScalarInt(sql, parameters.ToArray()) > 0;
        }

        private static HttpResponseMessage FileContent(byte[] bytes, string contentType, string fileName)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

            // 中文文件名走 RFC 5987：ASCII 兜底 + filename*，避免头部校验抛异常
            var safeName = string.IsNullOrWhiteSpace(fileName) ? "export" : fileName;
            var ascii = new string(safeName.Select(c => c <= 127 ? c : '_').ToArray());
            var header = "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(safeName);
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", header);
            return response;
        }
    }

    public class CardDeptRow
    {
        public int deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public int? parentId { get; set; }
        public int? parentIdCache { get; set; }
        public string parentNo { get; set; }
        public string parentName { get; set; }
        public int level { get; set; }
        public string chief { get; set; }
        public string duty { get; set; }
        public int? personCount { get; set; }
        public int activeCount { get; set; }
        public int activeDirect { get; set; }
        public int childCount { get; set; }
        public int deletedCount { get; set; }
        public bool? isDel { get; set; }
        public bool disabled { get { return isDel == true; } }
        public int? sortNo { get; set; }
        public string deptType { get; set; }
        public string addCol1 { get; set; }
        public string addCol2 { get; set; }
        public string remark { get; set; }
        public string telphone { get; set; }
        public DateTime? createTime { get; set; }
    }

    public class CardDeptCount
    {
        public int deptId { get; set; }
        public int cnt { get; set; }
    }

    public class CardDeptSaveRequest
    {
        public string DeptNo { get; set; }
        public string DeptName { get; set; }
        public int? ParentId { get; set; }
        public string Chief { get; set; }
        public string Duty { get; set; }
        public string Remark { get; set; }
        public string AddCol1 { get; set; }
        public string AddCol2 { get; set; }
        public int? SortNo { get; set; }
        public string DeptType { get; set; }
    }

    public class CardDeptStatusRequest
    {
        public bool Disabled { get; set; }
    }

    public class CardDeptSortRequest
    {
        public List<CardDeptSortItem> Items { get; set; }
    }

    public class CardDeptSortItem
    {
        public int DeptId { get; set; }
        public int SortNo { get; set; }
    }

    public class CardPersonBrief
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public string personType { get; set; }
        public string personTypeName { get; set; }
        public bool isDel { get; set; }
        public DateTime? updateTime { get; set; }
    }
}
