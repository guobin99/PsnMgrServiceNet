using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 人员档案：查询、新增、修改、注销、恢复、批量调动、导出。
    /// 主数据仍写 ST_Person；卡号与账户只读展示，开户/销户在账户与卡模块完成。
    /// 与 NetCore 版 CardPersonsController 接口契约一致。
    /// </summary>
    [RoutePrefix("api/card/persons")]
    public class BsPersonsController : ApiController
    {
        private const string BaseSelect = @"
SELECT p.Person_ID              AS personId,
       p.Person_No              AS personNo,
       p.Person_Name            AS personName,
       p.Dept_ID                AS deptId,
       d.Dept_No                AS deptNo,
       d.Dept_Name              AS deptName,
       p.Card_No                AS cardNo,
       p.Person_Type            AS personType,
       (SELECT TOP 1 Dict_Value FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_PERSONTYPE' AND Dict_Id = p.Person_Type) AS personTypeName,
       p.Cert_Name              AS certName,
       p.Cert_Code              AS certCode,
       p.Duty                   AS duty,
       (SELECT TOP 1 Dict_Value FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_DUTY' AND Dict_Id = p.Duty) AS dutyName,
       p.Title                  AS title,
       p.Nationality            AS nationality,
       (SELECT TOP 1 Dict_Value FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_NATIONALITY' AND Dict_Id = p.Nationality) AS nationalityName,
       p.Sex                    AS sex,
       p.Birthday               AS birthday,
       p.Is_Marry               AS isMarry,
       p.NativePlace            AS nativePlace,
       p.Address                AS address,
       p.Residence              AS residence,
       p.OnWork_Date            AS onWorkDate,
       p.OffWork_Date           AS offWorkDate,
       p.Is_Del                 AS isDel,
       p.Remark                 AS remark,
       p.mobile                 AS mobile,
       p.id_number              AS idNumber,
       p.update_time            AS updateTime,
       CASE WHEN DATALENGTH(ph.Photo) > 0 THEN 1 ELSE 0 END AS hasPhoto,
       c.Type_No                AS cardTypeNo,
       ct.Type_Name             AS cardTypeName,
       c.Card_State             AS cardState,
       c.Card_Balance           AS cardBalance,
       ISNULL(ext.BS_Face_Status, 0) AS faceStatus,
       ISNULL(STUFF((SELECT ',' + r.System_No
                       FROM dbo.ST_SubSysRight r
                      WHERE r.Person_ID = p.Person_ID
                      ORDER BY r.System_No
                        FOR XML PATH('')), 1, 1, ''), '') AS systems
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Department d  ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_PersonPhoto ph ON ph.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_Card c        ON c.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_CardType ct   ON ct.Type_No = c.Type_No
  LEFT JOIN dbo.BS_PersonExt ext ON ext.Person_ID = p.Person_ID";

        /// <summary>GET api/card/persons/list：分页查询，默认只查在册人员。
        /// 无参数入口 + 手工解析 query：本项目的 Web API 路由对多参数 action 会匹配失败（404），
        /// 无参数入口可正常命中，参数转交给 ListCore。</summary>
        [HttpGet]
        [Route("list")]
        [BsRequire("card:person:view")]
        public IHttpActionResult List()
        {
            var q = Request.GetQueryNameValuePairs()
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            Func<string, string> s = key => q.TryGetValue(key, out var v) ? v : null;

            int? deptId = null;
            if (int.TryParse(s("deptId"), out var deptValue)) deptId = deptValue;
            bool includeChildren = true;
            if (bool.TryParse(s("includeChildren"), out var includeValue)) includeChildren = includeValue;
            bool? hasPhoto = null;
            if (bool.TryParse(s("hasPhoto"), out var photoValue)) hasPhoto = photoValue;
            int.TryParse(s("page"), out var page);
            int.TryParse(s("pageSize"), out var pageSize);

            return ListCore(s("keyword"), deptId, includeChildren, s("personType"), s("status"),
                hasPhoto, s("updateFrom"), s("updateTo"), s("sortBy"), page, pageSize);
        }

        private IHttpActionResult ListCore(string keyword, int? deptId, bool includeChildren, string personType,
            string status, bool? hasPhoto, string updateFrom, string updateTo, string sortBy, int page, int pageSize)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = BuildFilter(db, keyword, deptId, includeChildren, personType, status, hasPhoto, updateFrom, updateTo, parameters);

                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person p " +
                                         "LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID " +
                                         "LEFT JOIN dbo.ST_PersonPhoto ph ON ph.Person_ID = p.Person_ID WHERE " + where,
                    parameters.ToArray());

                // 排序字段用内层派生表的别名（兼容级别 90 下 ROW_NUMBER 排序只能引用派生表列）。
                // 只在白名单内取值，避免拼接注入；卡号可能为空，空值统一排到末尾。
                string order;
                switch ((sortBy ?? string.Empty).ToLowerInvariant())
                {
                    case "update":
                        order = "q.updateTime DESC, q.personNo";
                        break;
                    case "personno":
                        order = "q.personNo, q.deptNo";
                        break;
                    case "personname":
                        order = "q.personName, q.personNo";
                        break;
                    case "cardno":
                        order = "CASE WHEN ISNULL(q.cardNo, '') = '' THEN 1 ELSE 0 END, q.cardNo, q.personNo";
                        break;
                    default:
                        order = "q.deptNo, q.personNo";
                        break;
                }

                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                // 兼容 SQL Server 2008 R2：用 ROW_NUMBER 代替 OFFSET/FETCH。
                var items = db.Query<CardPersonRow>(@"
SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY " + order + @") AS RowNum
    FROM (
" + BaseSelect + @"
 WHERE " + where + @"
    ) q
) t
WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size
ORDER BY t.RowNum", parameters.ToArray());

                ApplyMask(items);
                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/persons/next-no：预取下一个人员编号，不占号。</summary>
        [HttpGet]
        [Route("next-no")]
        [BsRequire("card:person:create")]
        public IHttpActionResult NextNo()
        {
            using (var db = SqlAccess.Open())
            {
                return BsApi.Ok(new { personNo = CardPersonNo.Peek(db) });
            }
        }

        /// <summary>
        /// GET api/card/persons/types：人员类型候选值。
        /// ST_Person.Person_Type 是自由文本（现场库 BM_PERSONTYPE 字典为空），
        /// 因此按实际已用的值去重统计，供下拉建议；录入仍允许任意新值。
        /// </summary>
        [HttpGet]
        [Route("types")]
        [BsRequire("card:person:view")]
        public IHttpActionResult Types()
        {
            using (var db = SqlAccess.Open())
            {
                var items = db.Query<CardPersonTypeRow>(@"
SELECT p.Person_Type AS personType, COUNT(1) AS personCount
  FROM dbo.ST_Person p
 WHERE ISNULL(p.Person_Type, '') <> ''
 GROUP BY p.Person_Type
 ORDER BY COUNT(1) DESC, p.Person_Type");
                return BsApi.Ok(new { items });
            }
        }

        /// <summary>GET api/card/persons/export：按筛选条件导出 xlsx。无参数入口，参数转交 ExportCore。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("card:person:export")]
        public IHttpActionResult Export()
        {
            var q = Request.GetQueryNameValuePairs()
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            Func<string, string> s = key => q.TryGetValue(key, out var v) ? v : null;

            int? deptId = null;
            if (int.TryParse(s("deptId"), out var deptValue)) deptId = deptValue;
            bool includeChildren = true;
            if (bool.TryParse(s("includeChildren"), out var includeValue)) includeChildren = includeValue;
            bool? hasPhoto = null;
            if (bool.TryParse(s("hasPhoto"), out var photoValue)) hasPhoto = photoValue;

            return ExportCore(s("keyword"), deptId, includeChildren, s("personType"), s("status"),
                hasPhoto, s("updateFrom"), s("updateTo"));
        }

        private IHttpActionResult ExportCore(string keyword, int? deptId, bool includeChildren, string personType,
            string status, bool? hasPhoto, string updateFrom, string updateTo)
        {
            const int limit = 50000;
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = BuildFilter(db, keyword, deptId, includeChildren, personType, status, hasPhoto, updateFrom, updateTo, parameters);
                var rows = db.Query<CardPersonRow>(BaseSelect + " WHERE " + where + " ORDER BY d.Dept_No, p.Person_No",
                    parameters.ToArray());
                if (rows.Count > limit) return BsApi.BadRequest("导出上限 " + limit + " 行，请缩小查询范围");

                ApplyMask(rows);
                var table = new List<string[]>
                {
                    new[] { "人员编号", "姓名", "部门", "卡号", "人员类型", "性别", "出生日期", "手机", "身份证号", "状态", "更新时间" },
                };
                foreach (var row in rows)
                {
                    table.Add(new[]
                    {
                        row.personNo ?? string.Empty,
                        row.personName ?? string.Empty,
                        row.deptName ?? string.Empty,
                        string.IsNullOrEmpty(row.cardNo) ? "未发卡" : row.cardNo,
                        row.personTypeName ?? row.personType ?? string.Empty,
                        CardRules.SexText(row.sex),
                        row.birthday.HasValue ? row.birthday.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
                        row.mobile ?? string.Empty,
                        row.idNumber ?? string.Empty,
                        row.isDel ? "已注销" : "在册",
                        row.updateTime.HasValue ? row.updateTime.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                    });
                }

                var bytes = CardXlsx.Build("人员档案", table, null);
                BsAudit.Log("card-person", "export", "person", null, null, new { total = rows.Count, keyword, deptId, status });
                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "persons_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx"));
            }
        }

        /// <summary>GET api/card/persons/{id}：详情，含卡摘要与子系统权限。</summary>
        [HttpGet]
        [Route("{id:int}")]
        [BsRequire("card:person:view")]
        public IHttpActionResult Detail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<CardPersonRow>(BaseSelect + " WHERE p.Person_ID = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("人员不存在");

                var systems = db.Query<CardSubSystemRef>(
                    "SELECT System_No AS systemNo FROM dbo.ST_SubSysRight WHERE Person_ID = @id", SqlSession.P("@id", id));
                var photo = db.QuerySingle<CardPhotoMeta>(@"
SELECT DATALENGTH(Photo) AS photoBytes, DATALENGTH(id_photo) AS idPhotoBytes, update_time AS updateTime
  FROM dbo.ST_PersonPhoto WHERE Person_ID = @id", SqlSession.P("@id", id));

                ApplyMask(new List<CardPersonRow> { row });

                return BsApi.Ok(new
                {
                    person = row,
                    systems = systems.Select(s => s.systemNo).ToList(),
                    photo = new
                    {
                        hasPhoto = (photo == null ? 0 : photo.photoBytes) > 0,
                        photoBytes = photo == null ? 0 : photo.photoBytes,
                        idPhotoBytes = photo == null ? 0 : photo.idPhotoBytes,
                        updateTime = photo == null ? (DateTime?)null : photo.updateTime,
                    },
                });
            }
        }

        /// <summary>POST api/card/persons：新增人员，事务内发号并写子系统权限。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:person:create")]
        public IHttpActionResult Create([FromBody] CardPersonSaveRequest request)
        {
            var validation = ValidateSave(request);
            if (validation != null) return validation;

            using (var db = SqlAccess.Open())
            {
                var error = ValidateBusiness(db, request, null);
                if (error != null) return error;

                db.Begin();
                try
                {
                    string personNo;
                    if (!string.IsNullOrWhiteSpace(request.PersonNo))
                    {
                        personNo = CardRules.Trim(request.PersonNo);
                    }
                    else
                    {
                        string allocError;
                        personNo = CardPersonNo.Next(db, out allocError);
                        if (personNo == null)
                        {
                            db.Rollback();
                            return BsApi.Fail(HttpStatusCode.BadRequest, "40007", allocError ?? "人员编号生成失败");
                        }
                    }

                    var personId = CardPersonNo.NextPersonId(db);
                    db.Exec(@"
INSERT INTO dbo.ST_Person
    (Person_ID, Dept_ID, Card_No, Person_No, Person_Name, Person_Type, Cert_Name, Cert_Code, Duty, Title,
     Nationality, Sex, Birthday, Is_Marry, NativePlace, Address, Residence, OnWork_Date, OffWork_Date,
     Is_Del, Remark, update_time, mobile, id_number)
VALUES
    (@personId, @deptId, '', @personNo, @personName, @personType, @certName, @certCode, @duty, @title,
     @nationality, @sex, @birthday, @isMarry, @nativePlace, @address, @residence, @onWorkDate, @offWorkDate,
     0, @remark, GETDATE(), @mobile, @idNumber)",
                        SqlSession.P("@personId", personId),
                        SqlSession.P("@deptId", request.DeptId),
                        SqlSession.P("@personNo", personNo),
                        SqlSession.P("@personName", CardUtil.Cut(request.PersonName, 20)),
                        SqlSession.P("@personType", CardUtil.Cut(request.PersonType, 20)),
                        SqlSession.P("@certName", CardUtil.Cut(request.CertName, 20)),
                        SqlSession.P("@certCode", CardUtil.Cut(request.CertCode, 20)),
                        SqlSession.P("@duty", CardUtil.Cut(request.Duty, 20)),
                        SqlSession.P("@title", CardUtil.Cut(request.Title, 20)),
                        SqlSession.P("@nationality", CardUtil.Cut(request.Nationality, 2)),
                        SqlSession.P("@sex", CardUtil.Cut(CardRules.NormalizeSex(request.Sex), 2)),
                        SqlSession.P("@birthday", CardRules.ParseDate(request.Birthday)),
                        SqlSession.P("@isMarry", request.IsMarry ?? false),
                        SqlSession.P("@nativePlace", CardUtil.Cut(request.NativePlace, 50)),
                        SqlSession.P("@address", CardUtil.Cut(request.Address, 50)),
                        SqlSession.P("@residence", CardUtil.Cut(request.Residence, 30)),
                        SqlSession.P("@onWorkDate", CardRules.NormalizeDate(request.OnWorkDate)),
                        SqlSession.P("@offWorkDate", CardRules.NormalizeDate(request.OffWorkDate)),
                        SqlSession.P("@remark", CardUtil.Cut(request.Remark, 50)),
                        SqlSession.P("@mobile", CardUtil.Cut(request.Mobile, 30)),
                        SqlSession.P("@idNumber", CardUtil.Cut(request.IdNumber, 30)));

                    SaveSubSystems(db, personId, request.Systems);
                    db.Exec(@"
IF NOT EXISTS (SELECT 1 FROM dbo.BS_PersonExt WHERE Person_ID = @id)
    INSERT INTO dbo.BS_PersonExt (Person_ID, BS_Source, BS_Face_Status, BS_Create_User, BS_Create_Time, BS_Update_User, BS_Update_Time)
    VALUES (@id, @source, 0, @user, GETDATE(), @user, GETDATE())
ELSE
    UPDATE dbo.BS_PersonExt SET BS_Update_User = @user, BS_Update_Time = GETDATE() WHERE Person_ID = @id",
                        SqlSession.P("@id", personId),
                        SqlSession.P("@source", string.IsNullOrWhiteSpace(request.Source) ? "BS" : CardUtil.Cut(request.Source, 20)),
                        SqlSession.P("@user", CurrentUser));

                    db.Commit();
                    BsAudit.Log("card-person", "create", "person", personId.ToString(CultureInfo.InvariantCulture),
                        null, new { personNo, request.PersonName, request.DeptId, systems = request.Systems });
                    return BsApi.Ok(new { personId, personNo, deptId = request.DeptId });
                }
                catch (SqlException ex)
                {
                    db.Rollback();
                    if (ex.Number == 2601 || ex.Number == 2627)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40004", "人员编号或卡号已存在");
                    throw;
                }
                catch (Exception)
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>PUT api/card/persons/{id}：字段级更新，只写发生变化的列。</summary>
        [HttpPut]
        [Route("{id:int}")]
        [BsRequire("card:person:update")]
        public IHttpActionResult Update(int id, [FromBody] CardPersonSaveRequest request)
        {
            using (var db = SqlAccess.Open())
            {
                var current = db.QuerySingle<CardPersonRow>(BaseSelect + " WHERE p.Person_ID = @id", SqlSession.P("@id", id));
                if (current == null) return BsApi.NotFound("人员不存在");
                if (current.isDel) return BsApi.StateConflict("人员已注销，请先恢复后再修改");

                var validation = ValidateSave(request);
                if (validation != null) return validation;

                var business = ValidateBusiness(db, request, id);
                if (business != null) return business;

                var sets = new List<string>();
                var parameters = new List<SqlParameter> { SqlSession.P("@id", id) };

                Action<string, string, string, string, int> add = (column, value, original, parameterName, maxLength) =>
                {
                    var text = CardUtil.Cut(value, maxLength);
                    if (string.Equals(text, (original ?? string.Empty).Trim(), StringComparison.Ordinal)) return;
                    sets.Add(column + " = " + parameterName);
                    parameters.Add(SqlSession.P(parameterName, text));
                };

                if (!string.IsNullOrWhiteSpace(request.PersonNo))
                {
                    var personNo = CardRules.Trim(request.PersonNo);
                    if (!string.Equals(personNo, (current.personNo ?? string.Empty).Trim(), StringComparison.Ordinal))
                    {
                        sets.Add("Person_No = @personNo");
                        parameters.Add(SqlSession.P("@personNo", personNo));
                    }
                }

                add("Person_Name", request.PersonName, current.personName, "@personName", 20);
                add("Person_Type", request.PersonType, current.personType, "@personType", 20);
                add("Cert_Name", request.CertName, current.certName, "@certName", 20);
                add("Cert_Code", request.CertCode, current.certCode, "@certCode", 20);
                add("Duty", request.Duty, current.duty, "@duty", 20);
                add("Title", request.Title, current.title, "@title", 20);
                add("Nationality", request.Nationality, current.nationality, "@nationality", 2);
                add("Sex", CardRules.NormalizeSex(request.Sex), current.sex, "@sex", 2);
                add("NativePlace", request.NativePlace, current.nativePlace, "@nativePlace", 50);
                add("Address", request.Address, current.address, "@address", 50);
                add("Residence", request.Residence, current.residence, "@residence", 30);
                add("Remark", request.Remark, current.remark, "@remark", 50);
                add("mobile", request.Mobile, current.mobile, "@mobile", 30);
                add("id_number", request.IdNumber, current.idNumber, "@idNumber", 30);
                add("OnWork_Date", CardRules.NormalizeDate(request.OnWorkDate), current.onWorkDate, "@onWorkDate", 10);
                add("OffWork_Date", CardRules.NormalizeDate(request.OffWorkDate), current.offWorkDate, "@offWorkDate", 10);

                if (request.Birthday != null || current.birthday != null)
                {
                    var birthday = CardRules.ParseDate(request.Birthday);
                    if (birthday != current.birthday)
                    {
                        sets.Add("Birthday = @birthday");
                        parameters.Add(SqlSession.P("@birthday", birthday));
                    }
                }

                var isMarry = request.IsMarry ?? false;
                if (isMarry != (current.isMarry ?? false))
                {
                    sets.Add("Is_Marry = @isMarry");
                    parameters.Add(SqlSession.P("@isMarry", isMarry));
                }

                if (request.DeptId != current.deptId)
                {
                    sets.Add("Dept_ID = @deptId");
                    parameters.Add(SqlSession.P("@deptId", request.DeptId));
                }

                if (sets.Count == 0) return BsApi.Ok(new { personId = id, changed = 0 }, "没有需要保存的修改");

                sets.Add("update_time = GETDATE()");
                var sql = "UPDATE dbo.ST_Person SET " + string.Join(", ", sets) + " WHERE Person_ID = @id AND ISNULL(Is_Del, 0) = 0";
                if (current.updateTime != null)
                {
                    sql += " AND update_time = @oldTime";
                    parameters.Add(SqlSession.P("@oldTime", current.updateTime));
                }

                var affected = db.Exec(sql, parameters.ToArray());
                if (affected == 0) return BsApi.Fail(HttpStatusCode.Conflict, "40903", "人员已被其他操作修改，请刷新后重试");

                if (request.Systems != null) SaveSubSystems(db, id, request.Systems);

                db.Exec(@"
IF NOT EXISTS (SELECT 1 FROM dbo.BS_PersonExt WHERE Person_ID = @id)
    INSERT INTO dbo.BS_PersonExt (Person_ID, BS_Source, BS_Face_Status, BS_Update_User, BS_Update_Time)
    VALUES (@id, 'BS', 0, @user, GETDATE())
ELSE
    UPDATE dbo.BS_PersonExt SET BS_Update_User = @user, BS_Update_Time = GETDATE() WHERE Person_ID = @id",
                    SqlSession.P("@id", id), SqlSession.P("@user", CurrentUser));

                var after = db.QuerySingle<CardPersonRow>(BaseSelect + " WHERE p.Person_ID = @id", SqlSession.P("@id", id));
                BsAudit.Log("card-person", "update", "person", id.ToString(CultureInfo.InvariantCulture), current, after);
                return BsApi.Ok(new { personId = id, changed = sets.Count - 1 });
            }
        }

        /// <summary>DELETE api/card/persons/{id}：注销（逻辑删除），必须先销户。</summary>
        [HttpDelete]
        [Route("{id:int}")]
        [BsRequire("card:person:delete")]
        public IHttpActionResult Delete(int id, string reason = null)
        {
            using (var db = SqlAccess.Open())
            {
                var current = db.QuerySingle<CardPersonRow>(BaseSelect + " WHERE p.Person_ID = @id", SqlSession.P("@id", id));
                if (current == null) return BsApi.NotFound("人员不存在");
                if (current.isDel) return BsApi.StateConflict("人员已注销");

                var cardCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Card WHERE Person_ID = @id", SqlSession.P("@id", id));
                if (cardCount > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40907", "该人员存在未销户账户，请先在账户与卡模块销户后再注销");

                db.Exec("UPDATE dbo.ST_Person SET Is_Del = 1, update_time = GETDATE() WHERE Person_ID = @id AND ISNULL(Is_Del, 0) = 0",
                    SqlSession.P("@id", id));
                db.Exec(@"IF NOT EXISTS (SELECT 1 FROM dbo.BS_PersonExt WHERE Person_ID = @id)
                              INSERT INTO dbo.BS_PersonExt (Person_ID, BS_Source, BS_Face_Status, BS_Update_User, BS_Update_Time)
                              VALUES (@id, 'BS', 0, @user, GETDATE())
                          ELSE UPDATE dbo.BS_PersonExt SET BS_Update_User = @user, BS_Update_Time = GETDATE() WHERE Person_ID = @id",
                    SqlSession.P("@id", id), SqlSession.P("@user", CurrentUser));

                BsAudit.Log("card-person", "delete", "person", id.ToString(CultureInfo.InvariantCulture),
                    new { isDel = false }, new { isDel = true, reason });
                return BsApi.Ok(new { personId = id });
            }
        }

        /// <summary>POST api/card/persons/{id}/restore：恢复已注销人员。</summary>
        [HttpPost]
        [Route("{id:int}/restore")]
        [BsRequire("card:person:delete")]
        public IHttpActionResult Restore(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var current = db.QuerySingle<CardPersonRow>(BaseSelect + " WHERE p.Person_ID = @id", SqlSession.P("@id", id));
                if (current == null) return BsApi.NotFound("人员不存在");
                if (!current.isDel) return BsApi.StateConflict("人员当前为在册状态");

                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_No = @no AND ISNULL(Is_Del, 0) = 0 AND Person_ID <> @id",
                    SqlSession.P("@no", current.personNo), SqlSession.P("@id", id));
                if (duplicated > 0)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40004",
                        "人员编号 " + current.personNo + " 已被在册人员占用，无法恢复");

                db.Exec("UPDATE dbo.ST_Person SET Is_Del = 0, update_time = GETDATE() WHERE Person_ID = @id",
                    SqlSession.P("@id", id));
                BsAudit.Log("card-person", "restore", "person", id.ToString(CultureInfo.InvariantCulture),
                    new { isDel = true }, new { isDel = false });
                return BsApi.Ok(new { personId = id });
            }
        }

        /// <summary>POST api/card/persons/move：批量调动。</summary>
        [HttpPost]
        [Route("move")]
        [BsRequire("card:person:update")]
        public IHttpActionResult Move([FromBody] CardPersonMoveRequest request)
        {
            if (request == null || request.PersonIds == null || request.PersonIds.Count == 0)
                return BsApi.BadRequest("请选择需要调动的人员");
            if (request.PersonIds.Count > 500) return BsApi.BadRequest("单次调动不得超过 500 人");

            using (var db = SqlAccess.Open())
            {
                var dept = db.QuerySingle<CardDeptBrief>(
                    "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Is_Del AS isDel FROM dbo.ST_Department WHERE Dept_ID = @id",
                    SqlSession.P("@id", request.DeptId));
                if (dept == null) return BsApi.BadRequest("目标部门不存在");
                if (dept.isDel == true) return BsApi.BadRequest("目标部门已停用，不能调入");

                db.Begin();
                try
                {
                    var affected = 0;
                    foreach (var personId in request.PersonIds.Distinct())
                    {
                        affected += db.Exec(
                            "UPDATE dbo.ST_Person SET Dept_ID = @deptId, update_time = GETDATE() WHERE Person_ID = @id AND ISNULL(Is_Del, 0) = 0",
                            SqlSession.P("@deptId", request.DeptId), SqlSession.P("@id", personId));
                    }
                    db.Commit();

                    RefreshDeptTotal(db);
                    BsAudit.Log("card-person", "move", "person", string.Join(",", request.PersonIds.Take(20)),
                        null, new { deptId = request.DeptId, affected });
                    return BsApi.Ok(new { affected, deptId = request.DeptId });
                }
                catch (Exception)
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /* ---------------- 内部方法 ---------------- */

        private static string CurrentUser
        {
            get { return BsIdentity.CurrentUserNo(); }
        }

        /// <summary>按权限决定是否脱敏：无 card:person:sensitive 时掩码身份证与手机。</summary>
        private static void ApplyMask(List<CardPersonRow> rows)
        {
            if (rows == null || rows.Count == 0) return;
            var userNo = CurrentUser;
            if (BsPermission.Has(userNo, "card:person:sensitive")) return;
            foreach (var row in rows)
            {
                row.idNumber = CardRules.MaskIdNumber(row.idNumber);
                row.mobile = CardRules.MaskMobile(row.mobile);
            }
        }

        private static string BuildFilter(SqlSession db, string keyword, int? deptId, bool includeChildren, string personType,
            string status, bool? hasPhoto, string updateFrom, string updateTo, List<SqlParameter> parameters)
        {
            var where = new StringBuilder("1 = 1");

            if (string.Equals(status, "deleted", StringComparison.OrdinalIgnoreCase))
                where.Append(" AND p.Is_Del = 1");
            else if (!string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
                where.Append(" AND ISNULL(p.Is_Del, 0) = 0");

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where.Append(" AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key OR p.Card_No LIKE @key OR p.mobile LIKE @key)");
                parameters.Add(SqlSession.P("@key", "%" + keyword.Trim() + "%"));
            }

            if (deptId.HasValue && deptId.Value > 0)
            {
                if (includeChildren)
                {
                    var deptNo = db.Scalar("SELECT Dept_No FROM dbo.ST_Department WHERE Dept_ID = @id", SqlSession.P("@id", deptId.Value));
                    var prefix = deptNo == null ? string.Empty : Convert.ToString(deptNo, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (prefix.Trim().Length == 0) return "1 = 0";
                    where.Append(" AND (d.Dept_No = @deptNo OR d.Dept_No LIKE @deptLike)");
                    parameters.Add(SqlSession.P("@deptNo", prefix.Trim()));
                    parameters.Add(SqlSession.P("@deptLike", prefix.Trim() + "%"));
                }
                else
                {
                    where.Append(" AND p.Dept_ID = @deptId");
                    parameters.Add(SqlSession.P("@deptId", deptId.Value));
                }
            }

            if (!string.IsNullOrWhiteSpace(personType))
            {
                where.Append(" AND p.Person_Type = @personType");
                parameters.Add(SqlSession.P("@personType", personType.Trim()));
            }

            if (hasPhoto.HasValue)
            {
                where.Append(hasPhoto.Value ? " AND DATALENGTH(ph.Photo) > 0" : " AND ISNULL(DATALENGTH(ph.Photo), 0) = 0");
            }

            var from = CardRules.ParseDate(updateFrom);
            if (from.HasValue)
            {
                where.Append(" AND p.update_time >= @from");
                parameters.Add(SqlSession.P("@from", from.Value));
            }
            var to = CardRules.ParseDate(updateTo);
            if (to.HasValue)
            {
                where.Append(" AND p.update_time < @to");
                parameters.Add(SqlSession.P("@to", to.Value.AddDays(1)));
            }

            return where.ToString();
        }

        private static IHttpActionResult ValidateSave(CardPersonSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (!CardRules.IsValidName(request.PersonName)) return BsApi.BadRequest("姓名必填，且不超过 20 个字符");
            if (request.DeptId == null || request.DeptId <= 0) return BsApi.BadRequest("请选择所属部门");
            if (!string.IsNullOrWhiteSpace(request.PersonNo) && !CardRules.IsValidPersonNo(request.PersonNo))
                return BsApi.BadRequest("人员编号需为 2 至 20 位字母或数字");
            if (!CardRules.IsValidMobile(request.Mobile)) return BsApi.BadRequest("手机号格式不正确");
            if (!CardRules.IsValidIdNumber(request.IdNumber)) return BsApi.BadRequest("身份证号需为 15 或 18 位");
            if (!string.IsNullOrWhiteSpace(request.OnWorkDate) && CardRules.ParseDate(request.OnWorkDate) == null)
                return BsApi.BadRequest("参加工作时间格式应为 yyyy-MM-dd");
            if (!string.IsNullOrWhiteSpace(request.OffWorkDate) && CardRules.ParseDate(request.OffWorkDate) == null)
                return BsApi.BadRequest("离职时间格式应为 yyyy-MM-dd");
            return null;
        }

        private static IHttpActionResult ValidateBusiness(SqlSession db, CardPersonSaveRequest request, int? personId)
        {
            var dept = db.QuerySingle<CardDeptBrief>(
                "SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName, Is_Del AS isDel FROM dbo.ST_Department WHERE Dept_ID = @id",
                SqlSession.P("@id", request.DeptId));
            if (dept == null) return BsApi.BadRequest("所属部门不存在");
            if (dept.isDel == true) return BsApi.BadRequest("所属部门已停用");

            if (!string.IsNullOrWhiteSpace(request.PersonNo))
            {
                var personNo = CardRules.Trim(request.PersonNo);
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_No = @no AND ISNULL(Is_Del, 0) = 0 AND Person_ID <> @id",
                    SqlSession.P("@no", personNo), SqlSession.P("@id", personId ?? 0));
                if (duplicated > 0)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40004", "人员编号 " + personNo + " 已被占用");
            }

            return null;
        }

        /// <summary>整体替换人员的子系统权限，ST 为平台核心，始终保留。</summary>
        private static void SaveSubSystems(SqlSession db, int personId, List<string> systems)
        {
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ST" };
            var available = db.Query<CardSubSystemRef>("SELECT System_No AS systemNo FROM dbo.ST_SubSystem");
            foreach (var item in available.Where(i => !string.IsNullOrWhiteSpace(i.systemNo))) allowed.Add(item.systemNo.Trim());

            var target = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ST" };
            if (systems != null)
            {
                foreach (var system in systems.Where(s => !string.IsNullOrWhiteSpace(s)))
                    if (allowed.Contains(system.Trim())) target.Add(system.Trim());
            }

            var existing = db.Query<CardSubSystemRef>(
                "SELECT System_No AS systemNo FROM dbo.ST_SubSysRight WHERE Person_ID = @id", SqlSession.P("@id", personId))
                .Select(s => s.systemNo ?? string.Empty).ToList();

            foreach (var system in existing)
            {
                if (!target.Contains(system))
                    db.Exec("DELETE FROM dbo.ST_SubSysRight WHERE Person_ID = @id AND System_No = @system",
                        SqlSession.P("@id", personId), SqlSession.P("@system", system));
            }

            foreach (var system in target)
            {
                if (existing.Contains(system, StringComparer.OrdinalIgnoreCase)) continue;
                db.Exec("INSERT INTO dbo.ST_SubSysRight (Person_ID, System_No) VALUES (@id, @system)",
                    SqlSession.P("@id", personId), SqlSession.P("@system", system));
            }
        }

        private static void RefreshDeptTotal(SqlSession db)
        {
            db.Exec(@"
UPDATE sd
   SET Dept_Total = ISNULL(x.Cnt, 0)
  FROM dbo.ST_Department sd
  LEFT JOIN (SELECT Dept_ID, COUNT(1) AS Cnt FROM dbo.ST_Person WHERE ISNULL(Is_Del, 0) = 0 GROUP BY Dept_ID) x
    ON x.Dept_ID = sd.Dept_ID");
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

    public class CardPersonSaveRequest
    {
        public string PersonNo { get; set; }
        public string PersonName { get; set; }
        public int? DeptId { get; set; }
        public string PersonType { get; set; }
        public string CertName { get; set; }
        public string CertCode { get; set; }
        public string Duty { get; set; }
        public string Title { get; set; }
        public string Nationality { get; set; }
        public string Sex { get; set; }
        public string Birthday { get; set; }
        public bool? IsMarry { get; set; }
        public string NativePlace { get; set; }
        public string Address { get; set; }
        public string Residence { get; set; }
        public string OnWorkDate { get; set; }
        public string OffWorkDate { get; set; }
        public string Remark { get; set; }
        public string Mobile { get; set; }
        public string IdNumber { get; set; }
        public string Source { get; set; }
        public List<string> Systems { get; set; }
    }

    public class CardPersonMoveRequest
    {
        public List<int> PersonIds { get; set; }
        public int DeptId { get; set; }
    }

    public class CardSubSystemRef
    {
        public string systemNo { get; set; }
        public string systemName { get; set; }
    }

    public class CardPhotoMeta
    {
        public int photoBytes { get; set; }
        public int idPhotoBytes { get; set; }
        public DateTime? updateTime { get; set; }
    }

    public class CardDeptBrief
    {
        public int deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public bool? isDel { get; set; }
    }
}
