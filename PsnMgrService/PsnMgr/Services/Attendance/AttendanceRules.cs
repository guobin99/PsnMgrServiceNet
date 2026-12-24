using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤规则：元数据驱动读取/校验/保存 34 项 KQ_SysParam 参数；同名参数以 Param_ID 最大行为有效行。</summary>
    public static class AttendanceRules
    {
        private class Meta
        {
            public string ParamCode { get; set; }
            public string DisplayName { get; set; }
            public string ParamGroup { get; set; }
            public int ValueType { get; set; }
            public int? MinValue { get; set; }
            public int? MaxValue { get; set; }
            public string Options { get; set; }
            public string DefaultValue { get; set; }
            public bool IsVisible { get; set; }
            public bool IsReadonly { get; set; }
            public int SortNo { get; set; }
            public string HelpText { get; set; }
        }

        private class ParamRow
        {
            public int ParamId { get; set; }
            public string ParamCode { get; set; }
            public string ParamName { get; set; }
            public string ParamValue { get; set; }
        }

        private static readonly Dictionary<string, string> GroupLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "late_early", "迟到与早退" },
            { "convert", "换算基准" },
            { "leave_overtime", "请假与加班" },
            { "machine", "外进外出" },
            { "system", "系统" },
        };

        private static readonly Dictionary<int, string> TypeLabels = new Dictionary<int, string>
        {
            { 1, "整数" }, { 2, "开关" }, { 3, "单选" }, { 4, "文本" }, { 5, "日期" }
        };

        private static List<Meta> LoadMeta(SqlSession db)
        {
            return db.QueryRows(@"SELECT Param_Code, Display_Name, Param_Group, Value_Type, Min_Value, Max_Value, Options, Default_Value, Is_Visible, Is_Readonly, Sort_No, Help_Text
FROM dbo.BS_KqParamMeta ORDER BY Sort_No, Param_Code").Select(r => new Meta
            {
                ParamCode = Att.Str(r["Param_Code"]),
                DisplayName = Att.Str(r["Display_Name"]),
                ParamGroup = Att.Str(r["Param_Group"]),
                ValueType = Att.Int(r["Value_Type"], 1),
                MinValue = Att.NInt(r["Min_Value"]),
                MaxValue = Att.NInt(r["Max_Value"]),
                Options = r["Options"] == null ? null : Att.Str(r["Options"]),
                DefaultValue = r["Default_Value"] == null ? null : Att.Str(r["Default_Value"]),
                IsVisible = Att.Bool(r["Is_Visible"], true),
                IsReadonly = Att.Bool(r["Is_Readonly"], false),
                SortNo = Att.Int(r["Sort_No"]),
                HelpText = r["Help_Text"] == null ? null : Att.Str(r["Help_Text"]),
            }).ToList();
        }

        private static List<ParamRow> LoadParamRows(SqlSession db)
        {
            return db.QueryRows("SELECT Param_ID, Param_Code, Param_Name, Param_Value FROM dbo.KQ_SysParam ORDER BY Param_ID")
                .Select(r => new ParamRow
                {
                    ParamId = Att.Int(r["Param_ID"]),
                    ParamCode = Att.Str(r["Param_Code"]),
                    ParamName = Att.Str(r["Param_Name"]),
                    ParamValue = Att.Str(r["Param_Value"]),
                }).ToList();
        }

        private static Dictionary<string, ParamRow> EffectiveRows(List<ParamRow> rows)
        {
            var map = new Dictionary<string, ParamRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.OrderBy(r => r.ParamId))
            {
                if (string.IsNullOrEmpty(row.ParamCode)) continue;
                map[row.ParamCode] = row; // 升序覆盖：最终为 Param_ID 最大者
            }
            return map;
        }

        private static List<object> ParseOptions(string options)
        {
            var list = new List<object>();
            if (string.IsNullOrWhiteSpace(options)) return list;
            foreach (var part in options.Split(new[] { ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split(new[] { '=', '：', ':' }, 2);
                if (kv.Length == 2) list.Add(new { value = kv[0].Trim(), label = kv[1].Trim() });
                else list.Add(new { value = part.Trim(), label = part.Trim() });
            }
            return list;
        }

        private static object BuildItem(Meta m, ParamRow p)
        {
            return new
            {
                paramCode = m.ParamCode,
                displayName = string.IsNullOrEmpty(m.DisplayName) ? (p == null ? m.ParamCode : p.ParamName) : m.DisplayName,
                paramName = p == null ? m.DisplayName : p.ParamName,
                paramGroup = m.ParamGroup,
                groupLabel = GroupLabels.ContainsKey(m.ParamGroup ?? string.Empty) ? GroupLabels[m.ParamGroup] : m.ParamGroup,
                valueType = m.ValueType,
                valueTypeText = TypeLabels.ContainsKey(m.ValueType) ? TypeLabels[m.ValueType] : "文本",
                minValue = m.MinValue,
                maxValue = m.MaxValue,
                options = m.Options,
                optionItems = ParseOptions(m.Options),
                defaultValue = m.DefaultValue,
                value = p == null ? null : p.ParamValue,
                paramId = p == null ? 0 : p.ParamId,
                isVisible = m.IsVisible,
                isReadonly = m.IsReadonly,
                sortNo = m.SortNo,
                helpText = m.HelpText,
            };
        }

        private static List<object> BuildDuplicates(List<ParamRow> rows)
        {
            return rows.GroupBy(r => r.ParamCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => (object)new
                {
                    paramCode = g.Key,
                    count = g.Count(),
                    rows = g.OrderBy(r => r.ParamId).Select(r => new { paramId = r.ParamId, value = r.ParamValue }).ToList(),
                }).ToList();
        }

        /// <summary>对当前有效值做只提示不阻断的体检（分段重叠、历史越界）。</summary>
        private static List<string> CollectWarnings(Dictionary<string, string> values)
        {
            var warnings = new List<string>();
            foreach (var prefix in new[] { "Late", "Early" })
            {
                for (var i = 1; i <= 3; i++)
                {
                    int s, e, nextS;
                    if (TryInt(values, prefix + i + "S", out s) && TryInt(values, prefix + i + "E", out e))
                    {
                        if (e < s) warnings.Add(prefix + i + " 段结束(" + e + ")小于开始(" + s + ")");
                        if (i < 3 && TryInt(values, prefix + (i + 1) + "S", out nextS) && nextS < e)
                            warnings.Add((prefix == "Late" ? "迟到" : "早退") + "第 " + i + " 段结束(" + e + ")晚于第 " + (i + 1) + " 段开始(" + nextS + ")，存在分段重叠");
                    }
                }
            }
            return warnings;
        }

        private static bool TryInt(Dictionary<string, string> values, string code, out int value)
        {
            value = 0;
            string raw;
            if (!values.TryGetValue(code, out raw) || string.IsNullOrWhiteSpace(raw)) return false;
            return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        public static AttResult GetRules()
        {
            using (var db = SqlAccess.Open())
            {
                var meta = LoadMeta(db);
                var rows = LoadParamRows(db);
                var effective = EffectiveRows(rows);
                var items = meta.Select(m =>
                {
                    ParamRow p;
                    effective.TryGetValue(m.ParamCode, out p);
                    return BuildItem(m, p);
                }).ToList();
                var groups = meta.Where(m => !string.IsNullOrEmpty(m.ParamGroup)).Select(m => m.ParamGroup).Distinct()
                    .Select(g => new { key = g, label = GroupLabels.ContainsKey(g) ? GroupLabels[g] : g }).ToList();
                var values = effective.ToDictionary(kv => kv.Key, kv => kv.Value.ParamValue ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                var warnings = CollectWarnings(values);
                // 只读项由月报/排班维护，规则页只读展示
                var systemNotes = new List<string>();
                if (!values.ContainsKey("LastMonthlyDate") || string.IsNullOrWhiteSpace(values["LastMonthlyDate"])) systemNotes.Add("尚未结算考勤月报（LastMonthlyDate 为空），当前不能办理账套结转");
                if (!values.ContainsKey("Is_SaturdayOrSunday")) systemNotes.Add("尚未写入排班是否包含周六周日参数");
                return AttResult.Success(new
                {
                    items = items,
                    groups = groups,
                    duplicates = BuildDuplicates(rows),
                    warnings = warnings,
                    systemNotes = systemNotes,
                    version = meta.Select(m =>
                    {
                        ParamRow p;
                        effective.TryGetValue(m.ParamCode, out p);
                        return new { paramCode = m.ParamCode, paramId = p == null ? 0 : p.ParamId };
                    }).ToList(),
                });
            }
        }

        public static AttResult GetMeta()
        {
            using (var db = SqlAccess.Open())
            {
                var items = LoadMeta(db).Select(m => new
                {
                    paramCode = m.ParamCode,
                    displayName = m.DisplayName,
                    paramGroup = m.ParamGroup,
                    valueType = m.ValueType,
                    minValue = m.MinValue,
                    maxValue = m.MaxValue,
                    options = m.Options,
                    optionItems = ParseOptions(m.Options),
                    defaultValue = m.DefaultValue,
                    isVisible = m.IsVisible,
                    isReadonly = m.IsReadonly,
                    sortNo = m.SortNo,
                    helpText = m.HelpText,
                }).ToList();
                return AttResult.Success(new { items = items, total = items.Count });
            }
        }

        public static AttResult Save(AttRuleSaveRequest request, string userNo)
        {
            if (request == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var items = (request.Items ?? new List<AttRuleItemRequest>()).Where(i => i != null && !string.IsNullOrWhiteSpace(i.ParamCode)).ToList();
            if (items.Count == 0) return AttResult.Fail(400, "40001", "没有需要保存的参数变更");

            using (var db = SqlAccess.Open())
            {
                var meta = LoadMeta(db);
                var metaMap = meta.ToDictionary(m => m.ParamCode, StringComparer.OrdinalIgnoreCase);
                var rows = LoadParamRows(db);
                var effective = EffectiveRows(rows);
                var versionMap = (request.Version ?? new List<AttRuleVersionRequest>()).Where(v => v != null && !string.IsNullOrWhiteSpace(v.ParamCode))
                    .GroupBy(v => v.ParamCode, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().ParamId, StringComparer.OrdinalIgnoreCase);

                // 去重（同一参数提交多次时以最后一次为准）
                var submitted = new Dictionary<string, AttRuleItemRequest>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in items) submitted[it.ParamCode.Trim()] = it;

                // 只读参数拦截
                var readonlyCodes = submitted.Keys.Where(c => metaMap.ContainsKey(c) && metaMap[c].IsReadonly).ToList();
                if (readonlyCodes.Count > 0)
                {
                    Att.Audit(db, userNo, "rule", "reject-readonly", "KQ_SysParam", string.Join(",", readonlyCodes), null, null, "尝试提交只读参数：" + string.Join(",", readonlyCodes));
                    return AttResult.Fail(403, Att.CodeReadonly, "参数 " + string.Join("、", readonlyCodes.Select(c => metaMap[c].DisplayName)) + " 为只读参数，由月报/排班维护，规则页不可修改");
                }

                // 版本校验（并发）
                foreach (var kv in versionMap)
                {
                    ParamRow current;
                    effective.TryGetValue(kv.Key, out current);
                    var currentId = current == null ? 0 : current.ParamId;
                    if (currentId != kv.Value)
                        return AttResult.Fail(409, Att.CodeParam, "参数 " + kv.Key + " 已被他人修改（有效行已变化），请刷新后重试");
                }

                // 合法性与范围
                var errors = new List<string>();
                foreach (var kv in submitted)
                {
                    var code = kv.Key;
                    Meta m;
                    if (!metaMap.TryGetValue(code, out m)) { errors.Add("未知参数：" + code); continue; }
                    var value = (kv.Value.Value ?? string.Empty).Trim();
                    ValidateOne(m, value, errors);
                }
                if (errors.Count > 0) return AttResult.Fail(400, Att.CodeParam, string.Join("；", errors));

                // 计算保存后的有效值用于跨字段规则
                var allValues = effective.ToDictionary(kv => kv.Key, kv => kv.Value.ParamValue ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in submitted) allValues[kv.Key] = (kv.Value.Value ?? string.Empty).Trim();
                var crossErrors = ValidateCross(allValues, submitted.Keys);
                if (crossErrors.Count > 0) return AttResult.Fail(400, Att.CodeParam, string.Join("；", crossErrors));
                var warnings = CollectWarnings(allValues);

                var updated = 0;
                var resultItems = new List<object>();
                db.Begin();
                try
                {
                    foreach (var kv in submitted)
                    {
                        var code = kv.Key;
                        var m = metaMap[code];
                        var value = (kv.Value.Value ?? string.Empty).Trim();
                        ParamRow current;
                        effective.TryGetValue(code, out current);
                        if (current != null)
                        {
                            var affected = db.Exec("UPDATE dbo.KQ_SysParam SET Param_Value=@v WHERE Param_ID=@id AND Param_Code=@c",
                                SqlSession.P("@v", Att.Cut(value, 100)), SqlSession.P("@id", current.ParamId), SqlSession.P("@c", current.ParamCode));
                            if (affected != 1) throw new InvalidOperationException("参数 " + code + " 更新影响行数异常");
                            if (!string.Equals(current.ParamValue ?? string.Empty, value, StringComparison.Ordinal))
                            {
                                Att.Audit(db, userNo, "rule", "update", "KQ_SysParam", code, current.ParamValue, value, m.DisplayName);
                                updated++;
                            }
                            resultItems.Add(new { paramCode = code, ok = true, value = value });
                        }
                        else
                        {
                            // 现场缺少该参数行时补插一条，保证 CS 读取不受影响
                            db.Exec("INSERT INTO dbo.KQ_SysParam(Param_Code, Param_Name, Param_Value) VALUES (@c, @n, @v)",
                                SqlSession.P("@c", m.ParamCode), SqlSession.P("@n", Att.Cut(m.DisplayName, 40)), SqlSession.P("@v", Att.Cut(value, 100)));
                            Att.Audit(db, userNo, "rule", "insert", "KQ_SysParam", code, null, value, m.DisplayName);
                            updated++;
                            resultItems.Add(new { paramCode = code, ok = true, value = value, inserted = true });
                        }
                    }
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    return AttResult.Fail(500, "50001", "保存考勤规则失败，已回滚：" + ex.Message);
                }

                return AttResult.Success(new
                {
                    updated = updated,
                    items = resultItems,
                    warnings = warnings,
                    message = updated == 0 ? "没有参数发生变化" : "已保存 " + updated + " 项变更，将在下次考勤计算生效",
                }, warnings.Count > 0 ? string.Join("；", warnings) : null);
            }
        }

        private static void ValidateOne(Meta m, string value, List<string> errors)
        {
            var name = string.IsNullOrEmpty(m.DisplayName) ? m.ParamCode : m.DisplayName;
            if (m.ValueType == 2 || m.ValueType == 3 || m.ValueType == 1)
            {
                if (string.IsNullOrWhiteSpace(value)) { errors.Add(name + " 不能为空"); return; }
            }
            if (m.ValueType == 1)
            {
                int n;
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) { errors.Add(name + " 必须为整数"); return; }
                if (m.MinValue.HasValue && n < m.MinValue.Value) { errors.Add(name + " 不能小于 " + m.MinValue.Value); return; }
                if (m.MaxValue.HasValue && n > m.MaxValue.Value) { errors.Add(name + " 不能大于 " + m.MaxValue.Value); return; }
                if (string.Equals(m.ParamCode, "KQ_Card", StringComparison.OrdinalIgnoreCase) && (n < 5 || n > 10))
                    errors.Add("考勤卡位数仅允许 5 到 10 位");
                if (string.Equals(m.ParamCode, "Decimal", StringComparison.OrdinalIgnoreCase) && (n < 0 || n > 4))
                    errors.Add("工时保留小数位范围为 0–4");
            }
            else if (m.ValueType == 2)
            {
                if (value != "0" && value != "1") errors.Add(name + " 只能为 0 或 1");
            }
            else if (m.ValueType == 3)
            {
                var allowed = ParseOptions(m.Options).Select(o => (string)o.GetType().GetProperty("value").GetValue(o, null)).ToList();
                if (allowed.Count > 0 && !allowed.Contains(value)) errors.Add(name + " 取值不在允许范围（" + string.Join("/", allowed) + "）");
            }
            else if (m.ValueType == 5)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    DateTime d;
                    if (!Att.IsDate(value, out d)) errors.Add(name + " 日期格式应为 yyyy-MM-dd");
                }
            }
            else if (Att.DbLen(value) > 100) errors.Add(name + " 长度不能超过 100 字节");
        }

        private static List<string> ValidateCross(Dictionary<string, string> values, IEnumerable<string> submittedKeys)
        {
            var errors = new List<string>();
            var keys = new HashSet<string>(submittedKeys, StringComparer.OrdinalIgnoreCase);

            // 迟到/早退分段：结束不得小于开始
            foreach (var prefix in new[] { "Late", "Early" })
            {
                if (!keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
                for (var i = 1; i <= 3; i++)
                {
                    int s, e;
                    if (TryInt(values, prefix + i + "S", out s) && TryInt(values, prefix + i + "E", out e) && e < s)
                        errors.Add((prefix == "Late" ? "迟到" : "早退") + "第 " + i + " 段结束分钟(" + e + ")不能小于开始分钟(" + s + ")");
                }
            }
            // 所有阈值参数均可设置，交叉校验始终执行，不随 MinToHour / HourToDay 取值跳过
            int oneDay, halfDay, absOne, absHalf;
            if (keys.Any(k => new[] { "OneDay", "HalfDay", "Absent_OneDay", "Absent_HalfDay" }.Contains(k, StringComparer.OrdinalIgnoreCase))
                && TryInt(values, "OneDay", out oneDay) && TryInt(values, "HalfDay", out halfDay) && TryInt(values, "Absent_OneDay", out absOne) && TryInt(values, "Absent_HalfDay", out absHalf))
            {
                if (oneDay < halfDay) errors.Add("出勤比率：折算 1 天阈值(" + oneDay + "%)不得小于折算半天阈值(" + halfDay + "%)");
                if (absOne < absHalf) errors.Add("旷工比率：折算 1 天阈值(" + absOne + "%)不得小于折算半天阈值(" + absHalf + "%)");
            }
            int halfHour, oneHour, overDay;
            if (keys.Any(k => new[] { "HalfHour", "OneHour", "OverTimeDay" }.Contains(k, StringComparer.OrdinalIgnoreCase))
                && TryInt(values, "HalfHour", out halfHour) && TryInt(values, "OneHour", out oneHour) && TryInt(values, "OverTimeDay", out overDay))
            {
                if (!(halfHour < oneHour && oneHour < overDay * 60))
                    errors.Add("换算基准应满足：折算半小时分钟数(" + halfHour + ") < 折算 1 小时分钟数(" + oneHour + ") < 加班 1 天折算分钟数(" + (overDay * 60) + ")");
            }
            int outLeave, outIn;
            if (keys.Any(k => new[] { "KQ_OutLeave", "KQ_OutIn" }.Contains(k, StringComparer.OrdinalIgnoreCase))
                && TryInt(values, "KQ_OutLeave", out outLeave) && TryInt(values, "KQ_OutIn", out outIn))
            {
                if (!(outLeave < outIn)) errors.Add("外出判定机号下界(" + outLeave + ")必须小于外进判定机号下界(" + outIn + ")");
            }
            return errors;
        }
    }
}
