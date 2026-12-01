using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using CrystalDecisions.Shared;
using Newtonsoft.Json.Linq;
using E = CrystalDecisions.CrystalReports.Engine;
using DD = CrystalDecisions.ReportAppServer.DataDefModel;
using RD = CrystalDecisions.ReportAppServer.ReportDefModel;

namespace RptMcp
{
    internal static partial class ReportTools
    {
        /// <summary>Load, apply an edit, save. The edit returns a JObject describing what changed.</summary>
        private static JToken Edit(JObject a, Func<E.ReportDocument, JObject> edit)
        {
            // Inside batch_edit the document is already open and is saved once at the end.
            if (_batchDoc != null) return edit(_batchDoc) ?? new JObject();
            return ReportIO.With((string)a["path"], rd =>
            {
                var result = edit(rd) ?? new JObject();
                result.Merge(ReportIO.Save(rd, a));
                return result;
            });
        }

        [ThreadStatic] private static E.ReportDocument _batchDoc;

        internal static readonly string[] EditTools =
        {
            "set_formula", "delete_formula", "set_selection_formula", "add_parameter", "set_parameter", "delete_parameter",
            "add_group", "delete_group", "add_sort", "delete_sort", "add_running_total", "delete_running_total",
            "set_command_sql", "add_table", "set_datasource", "remove_table", "set_text", "set_text_with_fields", "set_object_props",
            "set_table_link",
            "set_section_props", "add_section", "delete_section", "move_object", "set_page_setup", "add_subreport", "set_subreport_links",
            "add_text_object", "add_field_object", "delete_object",
            "set_field_format", "set_condition_formula", "add_line", "add_box", "add_picture", "replace_picture",
            "remove_table_field"
        };

        /// <summary>Runs several edit tools on one loaded document: one load, one backup, one save, all-or-nothing.</summary>
        private static JToken BatchEdit(JObject a)
        {
            if (!(a["operations"] is JArray ops) || ops.Count == 0) throw new ToolError("operations must be a non-empty array.");
            if (_batchDoc != null) throw new ToolError("batch_edit cannot be nested.");
            // Validate the whole list before opening the report.
            for (int i = 0; i < ops.Count; i++)
            {
                if (!(ops[i] is JObject o)) throw new ToolError($"Operation {i + 1} is not an object.");
                if (!EditTools.Contains((string)o["tool"]))
                    throw new ToolError($"Operation {i + 1}: '{(string)o["tool"]}' is not an edit tool. Allowed: {string.Join(", ", EditTools)}.");
            }

            return ReportIO.With((string)a["path"], rd =>
            {
                var results = new JArray();
                _batchDoc = rd;
                try
                {
                    for (int i = 0; i < ops.Count; i++)
                    {
                        var op = (JObject)ops[i];
                        var tool = (string)op["tool"];
                        var args = (JObject)op.DeepClone();
                        args.Remove("tool");
                        args.Remove("output_path");
                        args["path"] = a["path"];
                        try
                        {
                            results.Add(new JObject { ["op"] = i + 1, ["tool"] = tool, ["result"] = _registry.Invoke(tool, args) });
                        }
                        catch (Exception ex)
                        {
                            throw new ToolError($"Operation {i + 1} ({tool}) failed, nothing was saved: {ToolRegistry.Describe(ex)}");
                        }
                    }
                }
                finally { _batchDoc = null; }

                var res = new JObject { ["operations"] = results };
                res.Merge(ReportIO.Save(rd, a));
                return res;
            });
        }

        private static string Sub(JObject a) => string.IsNullOrWhiteSpace((string)a["subreport"]) ? null : (string)a["subreport"];

        private static E.ReportObject EngineObject(E.ReportDocument rd, string name)
        {
            foreach (E.ReportObject o in rd.ReportDefinition.ReportObjects)
                if (Eq(o.Name, name)) return o;
            throw new ToolError($"Object '{name}' not found. Run inspect_report to list object names.");
        }

        // ---------- formulas ----------

        private static JToken SetFormula(JObject a) => Edit(a, main =>
        {
            var name = Norm((string)a["name"], "@");
            // Missing text is an error, not an empty formula (a misnamed argument would otherwise blank it silently).
            var text = (string)a["text"] ?? throw new ToolError("text is required (the formula text; \"\" for an empty formula).");
            var rd = ReportIO.Scope(main, Sub(a));
            var existing = rd.DataDefinition.FormulaFields.Cast<E.FormulaFieldDefinition>().FirstOrDefault(f => Eq(f.Name, name));
            if (existing != null)
            {
                var old = existing.Text;
                existing.Text = text;
                return new JObject { ["formula"] = name, ["action"] = "updated", ["old_text"] = old };
            }

            var ff = new DD.FormulaField
            {
                Name = name,
                Text = text,
                Syntax = Eq((string)a["syntax"], "basic") ? DD.CrFormulaSyntaxEnum.crFormulaSyntaxBasic : DD.CrFormulaSyntaxEnum.crFormulaSyntaxCrystal
            };
            Ras.For(main, Sub(a)).DataDef.FormulaFieldController.Add(ff);
            return new JObject { ["formula"] = name, ["action"] = "created" };
        });

        private static JToken DeleteFormula(JObject a) => Edit(a, main =>
        {
            var name = Norm((string)a["name"], "@");
            var ras = Ras.For(main, Sub(a));
            var f = ras.DataDef.DataDefinition.FormulaFields.Cast<DD.ISCRField>().FirstOrDefault(x => Eq(x.Name, name))
                    ?? throw new ToolError($"Formula '{name}' not found.");
            var removedObjects = GuardUsage(main, Sub(a), ras, f.FormulaForm, (bool?)a["force"] ?? false);
            ras.DataDef.FormulaFieldController.Remove(f);
            return new JObject { ["formula"] = name, ["action"] = "deleted", ["removed_objects"] = removedObjects };
        });

        /// <summary>
        /// Crystal silently deletes every object bound to a removed formula/parameter. Refuse when the field is
        /// still referenced unless force is set; with force, report which objects go with it.
        /// </summary>
        private static JArray GuardUsage(E.ReportDocument main, string sub, Ras ras, string formulaForm, bool force) =>
            GuardUsage(main, sub, ras, new[] { formulaForm }, formulaForm, force);

        /// <summary>
        /// Lists every place that references any of <paramref name="forms"/> (e.g. {@F}, {?P}, {Table.Col}):
        /// bound field objects, fields embedded in text objects, formulas, selection formulas, conditional
        /// (suppress/color/format) formulas, groups, sorts and SQL commands. Throws unless force is set.
        /// Returns the names of field objects bound directly to one of them.
        /// </summary>
        private static JArray GuardUsage(E.ReportDocument main, string sub, Ras ras, ICollection<string> forms, string label, bool force)
        {
            var usages = Usages(main, sub, ras, forms, out var boundObjects);
            if (usages.Count > 0 && !force)
                throw new ToolError($"{label} is still used by: {string.Join(", ", usages.Distinct())}. " +
                                    "Remove those usages first, or pass force=true (bound field objects are deleted with it; other references will break).");
            return new JArray(boundObjects);
        }

        /// <summary>Every place that references any of <paramref name="forms"/>; <paramref name="boundObjects"/> gets the field objects bound to one.</summary>
        private static List<string> Usages(E.ReportDocument main, string sub, Ras ras, ICollection<string> forms, out List<string> boundObjects)
        {
            bool Uses(string text) => text != null && forms.Any(f => text.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
            bool Is(string name) => forms.Any(f => Eq(f, name));

            boundObjects = ras.Objects().OfType<RD.FieldObject>().Where(o => Is(o.DataSourceName)).Select(o => o.Name).ToList();
            var usages = boundObjects.Select(n => "field object " + n).ToList();

            var rd = ReportIO.Scope(main, sub);
            usages.AddRange(rd.ReportDefinition.ReportObjects.OfType<E.TextObject>()
                .Where(t => Uses(t.Text)).Select(t => "text object " + t.Name));

            var dd = rd.DataDefinition;
            usages.AddRange(dd.FormulaFields.Cast<E.FormulaFieldDefinition>()
                .Where(x => !Is(x.FormulaName) && Uses(x.Text)).Select(x => "formula " + x.FormulaName));
            if (Uses(dd.RecordSelectionFormula)) usages.Add("record selection");
            if (Uses(dd.GroupSelectionFormula)) usages.Add("group selection");
            usages.AddRange(dd.Groups.Cast<E.Group>().Where(g => Is(g.ConditionField?.FormulaName)).Select(g => "group on " + g.ConditionField.FormulaName));
            usages.AddRange(dd.SortFields.Cast<E.SortField>().Where(s => Is(s.Field?.FormulaName)).Select(s => "sort on " + s.Field.FormulaName));
            usages.AddRange(ras.Db.Database.Tables.Cast<DD.Table>().OfType<DD.CommandTable>()
                .Where(t => Uses(t.CommandText)).Select(t => "SQL command " + t.Alias));
            foreach (var item in ras.AllConditions())
                foreach (var c in item.Value.Where(c => Uses(c.Value)))
                    usages.Add($"condition {item.Key}.{c.Key}");
            // A link from the main report to a field of this table keeps the table alive.
            // Only the side of the link that belongs to the scope being checked counts: the other
            // side lives in the subreport, which has its own copy of the tables.
            foreach (var (subName, link) in SubreportLinksUsing(main, null, null))
                if (LinkUsesField(link, forms, sub != null))
                    usages.Add($"subreport link {subName}: {link.MainReportFieldName} -> {link.SubreportFieldName}");
            foreach (DD.RunningTotalField rt in ras.DataDef.DataDefinition.RunningTotalFields)
                if (!Is(rt.FormulaForm) && (Is(rt.SummarizedField?.FormulaForm) || Is(ConditionText(rt.EvaluateCondition)) || Is(ConditionText(rt.ResetCondition))
                                            || Uses(rt.EvaluateCondition as string) || Uses(rt.ResetCondition as string)))
                    usages.Add("running total " + rt.Name);
            return usages;
        }

        /// <summary>The field (or group field) a running total condition refers to, or the formula text.</summary>
        private static string ConditionText(object condition) =>
            condition is DD.ISCRField f ? f.FormulaForm : condition is DD.Group g ? g.ConditionField?.FormulaForm : condition as string;

        private static JToken SetSelectionFormula(JObject a) => Edit(a, main =>
        {
            var dd = ReportIO.Scope(main, Sub(a)).DataDefinition;
            var formula = (string)a["formula"] ?? "";
            if (Eq((string)a["kind"], "group"))
            {
                var old = dd.GroupSelectionFormula;
                dd.GroupSelectionFormula = formula;
                return new JObject { ["group_selection"] = formula, ["old"] = old };
            }
            var oldRec = dd.RecordSelectionFormula;
            dd.RecordSelectionFormula = formula;
            return new JObject { ["record_selection"] = formula, ["old"] = oldRec };
        });

        // ---------- parameters ----------

        private static DD.CrFieldValueTypeEnum ValueType(string type)
        {
            switch ((type ?? "string").ToLowerInvariant())
            {
                case "string": return DD.CrFieldValueTypeEnum.crFieldValueTypeStringField;
                case "number": return DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField;
                case "currency": return DD.CrFieldValueTypeEnum.crFieldValueTypeCurrencyField;
                case "boolean": return DD.CrFieldValueTypeEnum.crFieldValueTypeBooleanField;
                case "date": return DD.CrFieldValueTypeEnum.crFieldValueTypeDateField;
                case "datetime": return DD.CrFieldValueTypeEnum.crFieldValueTypeDateTimeField;
                case "time": return DD.CrFieldValueTypeEnum.crFieldValueTypeTimeField;
                default: throw new ToolError("Unknown parameter type: " + type);
            }
        }

        private static object ConvertValue(string value, DD.CrFieldValueTypeEnum type)
        {
            switch (type)
            {
                case DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField:
                case DD.CrFieldValueTypeEnum.crFieldValueTypeCurrencyField:
                    return decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                case DD.CrFieldValueTypeEnum.crFieldValueTypeBooleanField:
                    return bool.Parse(value);
                case DD.CrFieldValueTypeEnum.crFieldValueTypeDateField:
                case DD.CrFieldValueTypeEnum.crFieldValueTypeDateTimeField:
                case DD.CrFieldValueTypeEnum.crFieldValueTypeTimeField:
                    return DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                default:
                    return value;
            }
        }

        private static JToken AddParameter(JObject a) => Edit(a, main =>
        {
            var name = Norm((string)a["name"], "?");
            var type = ValueType((string)a["type"]);
            var ras = Ras.For(main, Sub(a));
            if (ras.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>().Any(p => Eq(p.Name, name)))
                throw new ToolError($"Parameter '{name}' already exists.");

            var pf = new DD.ParameterField
            {
                Name = name,
                Type = type,
                ParameterType = DD.CrParameterFieldTypeEnum.crParameterFieldTypeReportParameter,
                AllowMultiValue = (bool?)a["allow_multiple"] ?? false,
                AllowCustomCurrentValues = true,
                ValueRangeKind = DD.CrParameterValueRangeKindEnum.crParameterValueRangeKindDiscrete,
            };
            var prompt = (string)a["prompt"];
            if (!string.IsNullOrEmpty(prompt)) pf.Description = prompt;
            if (a["default_values"] is JArray defs && defs.Count > 0)
            {
                var values = new DD.Values();
                foreach (var d in defs)
                    values.Add(new DD.ParameterFieldDiscreteValue { Value = ConvertValue((string)d, type) });
                pf.DefaultValues = values;
            }
            // A subreport's parameter controller refuses parameters without the subreport's name.
            if (Sub(a) != null) pf.ReportName = Sub(a);
            ras.DataDef.ParameterFieldController.Add(pf);
            return new JObject { ["parameter"] = name, ["action"] = "created" };
        });

        private static JToken DeleteParameter(JObject a) => Edit(a, main =>
        {
            var name = Norm((string)a["name"], "?");
            var ras = Ras.For(main, Sub(a));
            var p = ras.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>().FirstOrDefault(x => Eq(x.Name, name))
                    ?? throw new ToolError($"Parameter '{name}' not found.");
            var removedObjects = GuardUsage(main, Sub(a), ras, p.FormulaForm, (bool?)a["force"] ?? false);
            ras.DataDef.ParameterFieldController.Remove(p);
            return new JObject { ["parameter"] = name, ["action"] = "deleted", ["removed_objects"] = removedObjects };
        });

        private static JToken SetParameter(JObject a) => Edit(a, main =>
        {
            var name = Norm((string)a["name"], "?");
            var ras = Ras.For(main, Sub(a));
            var old = ras.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>().FirstOrDefault(x => Eq(x.Name, name)) as DD.ParameterField
                      ?? throw new ToolError($"Parameter '{name}' not found. Use add_parameter to create it.");
            var p = (DD.ParameterField)old.Clone(true);
            var done = new JArray();
            var defaults = a["default_values"];

            if (a["prompt"] != null) { p.Description = (string)a["prompt"]; done.Add("prompt"); }
            if (a["allow_multiple"] != null) { p.AllowMultiValue = (bool)a["allow_multiple"]; done.Add("allow_multiple"); }
            if (a["type"] != null)
            {
                var type = ValueType((string)a["type"]);
                if (type != old.Type)
                {
                    if (!ras.DataDef.ParameterFieldController.IsValidType(type)) throw new ToolError($"Crystal does not accept '{a["type"]}' as a parameter type.");
                    var usages = Usages(main, Sub(a), ras, new[] { old.FormulaForm }, out _);
                    if (usages.Count > 0 && !((bool?)a["force"] ?? false))
                        throw new ToolError($"Changing the type of {old.FormulaForm} can break: {string.Join(", ", usages.Distinct())}. Pass force=true to change it anyway.");
                    p.Type = type;
                    // Existing defaults are re-typed below unless new ones are given.
                    if (defaults == null && old.DefaultValues != null && old.DefaultValues.Count > 0)
                        defaults = new JArray(old.DefaultValues.Cast<object>().OfType<DD.ParameterFieldDiscreteValue>()
                            .Select(v => Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture)));
                    done.Add("type");
                }
            }
            if (defaults != null)
            {
                if (!(defaults is JArray defs)) throw new ToolError("default_values must be an array ([] clears them).");
                var values = new DD.Values();
                foreach (var d in defs)
                {
                    try { values.Add(new DD.ParameterFieldDiscreteValue { Value = ConvertValue((string)d, p.Type) }); }
                    catch (FormatException) { throw new ToolError($"Default value '{d}' is not a valid {p.Type.ToString().Replace("crFieldValueType", "").Replace("Field", "").ToLowerInvariant()}."); }
                }
                p.DefaultValues = values;
                done.Add("default_values");
            }
            if (done.Count == 0) throw new ToolError("Nothing to change: pass prompt, type, allow_multiple or default_values.");

            if (Sub(a) != null) p.ReportName = Sub(a);
            ras.DataDef.ParameterFieldController.Modify(old, p);
            var now = (DD.ParameterField)ras.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>().First(x => Eq(x.Name, name));
            return new JObject
            {
                ["parameter"] = name, ["changed"] = done,
                ["now"] = Compact(new JObject
                {
                    ["type"] = now.Type.ToString().Replace("crFieldValueType", "").Replace("Field", "").ToLowerInvariant(),
                    ["prompt"] = now.Description,
                    ["multiple"] = now.AllowMultiValue,
                    ["defaults"] = new JArray(now.DefaultValues.Cast<object>().OfType<DD.ParameterFieldDiscreteValue>().Select(v => ValueText(v.Value))),
                })
            };
        });

        // ---------- database ----------

        private static JToken SetCommandSql(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var logon = ReportIO.GetLogon(a);
            ras.Logon(logon);
            var alias = (string)a["table"];
            var target = ras.Db.Database.Tables.Cast<DD.Table>()
                .OfType<DD.CommandTable>()
                .FirstOrDefault(t => string.IsNullOrWhiteSpace(alias) || Eq(t.Alias, alias));
            if (target == null)
            {
                var names = string.Join(", ", ras.Db.Database.Tables.Cast<DD.Table>().Select(t => $"{t.Alias} ({(t is DD.CommandTable ? "command" : "table")})"));
                throw new ToolError($"No SQL command table{(string.IsNullOrWhiteSpace(alias) ? "" : " '" + alias + "'")} found. Tables: {names}");
            }

            var old = target.CommandText;
            var nt = (DD.CommandTable)target.Clone(true);
            nt.CommandText = (string)a["sql"];
            ApplyCredentials(nt.ConnectionInfo, logon);
            ras.Db.SetTableLocation(target, nt);

            // SetTableLocation does not rebuild the field list of the model: the columns the old
            // query returned stay in it, and a model that lists columns the new query does not
            // return makes the report invalid ("Invalid database argument"). Purge them, so a
            // command table can be narrowed (fewer columns = far less data over the wire).
            var removed = PurgeStaleFields(nt, nt.CommandText, main, Sub(a), ras, (bool?)a["force"] ?? false);

            var o = new JObject { ["table"] = target.Alias, ["old_sql"] = old };
            if (removed.Count > 0) o["removed_fields"] = new JArray(removed);
            return o;
        });

        /// <summary>
        /// Removes from the model of a command table the fields that the new query no longer
        /// returns. Returns the names removed; empty when nothing had to be removed (or when the
        /// column list of the query could not be read with certainty - then nothing is touched).
        /// </summary>
        private static List<string> PurgeStaleFields(DD.CommandTable table, string sql, E.ReportDocument main, string sub, Ras ras, bool force)
        {
            var removed = new List<string>();
            var wanted = OutputColumns(sql);
            if (wanted == null) return removed;          // the query could not be parsed: do not touch anything
            var stale = table.DataFields.Cast<DD.ISCRField>()
                           .Where(f => !wanted.Contains(f.Name))
                           .Select(f => f.Name).ToList();
            if (stale.Count == 0) return removed;

            // A field that is still used cannot just disappear: the objects bound to it would break.
            // Check each stale field on its own, so the message says which one blocks what.
            var blocked = new List<string>();
            var bound = new List<string>();
            foreach (var name in stale)
            {
                var u = Usages(main, sub, ras, new[] { "{" + table.Alias + "." + name + "}" }, out var bo);
                if (u.Count == 0) continue;
                blocked.Add(name + " -> " + string.Join("; ", u.Distinct()));
                bound.AddRange(bo);
            }
            if (blocked.Count > 0 && !force)
                throw new ToolError($"The new query does not return these fields and they are still used: " +
                                    $"{string.Join(" | ", blocked.Take(12))}{(blocked.Count > 12 ? " | ..." : "")}. " +
                                    "Remove those usages first, or pass force=true (the field objects bound to them are deleted with it).");

            foreach (var name in bound.Distinct())
                ras.ReportDef.ReportObjectController.Remove(ras.Object(name));

            foreach (var name in stale)
            {
                int idx = -1;
                for (int i = 0; i < table.DataFields.Count; i++)
                    if (Eq(((DD.ISCRField)table.DataFields[i]).Name, name)) { idx = i; break; }
                if (idx < 0) continue;
                table.DataFields.Remove(idx);
                removed.Add(name);
            }
            return removed;
        }

        /// <summary>
        /// The names of the columns a query returns, read from the SELECT list. Returns null when
        /// the query cannot be read with certainty (then the caller must not remove anything).
        /// </summary>
        private static HashSet<string> OutputColumns(string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return null;
            int sel = sql.IndexOf("SELECT", StringComparison.OrdinalIgnoreCase);
            if (sel < 0) return null;
            int from = -1, depth = 0;
            for (int i = sel + 6; i < sql.Length; i++)
            {
                char ch = sql[i];
                if (ch == '(') depth++;
                else if (ch == ')') depth--;
                else if (depth == 0 && (ch == 'F' || ch == 'f') && sql.Substring(i).StartsWith("FROM", StringComparison.OrdinalIgnoreCase)
                         && (i == 0 || !char.IsLetterOrDigit(sql[i - 1])))
                { from = i; break; }
            }
            if (from < 0) return null;

            var list = sql.Substring(sel + 6, from - sel - 6);
            var items = new List<string>();
            depth = 0; var cur = new System.Text.StringBuilder(); bool inStr = false;
            for (int i = 0; i < list.Length; i++)
            {
                char ch = list[i];
                if (ch == '\'') inStr = !inStr;
                if (!inStr)
                {
                    if (ch == '(') depth++;
                    else if (ch == ')') depth--;
                    else if (ch == ',' && depth == 0) { items.Add(cur.ToString()); cur.Clear(); continue; }
                }
                cur.Append(ch);
            }
            if (cur.ToString().Trim().Length > 0) items.Add(cur.ToString());

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in items)
            {
                var item = raw.Trim();
                if (item.Length == 0) return null;
                var m = System.Text.RegularExpressions.Regex.Match(item, @"\bAS\s+""?([A-Za-z_][A-Za-z0-9_]*)""?\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) { names.Add(m.Groups[1].Value); continue; }
                // no alias: a plain column reference keeps its own name
                m = System.Text.RegularExpressions.Regex.Match(item, @"^\s*(?:[A-Za-z0-9_]+\.)?""?([A-Za-z_][A-Za-z0-9_]*)""?\s*$");
                if (m.Success) { names.Add(m.Groups[1].Value); continue; }
                return null;                              // unknown shape: do not remove anything
            }
            return names.Count > 0 ? names : null;
        }

        private static JToken RemoveTable(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var alias = (string)a["table"];
            var table = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias))
                        ?? throw new ToolError($"Table '{alias}' not found.");
            bool force = (bool?)a["force"] ?? false;
            // A table of a database that no longer exists (e.g. the tables of the previous ERP) cannot
            // even be resolved: Crystal tries to connect to read its columns and fails. When the caller
            // says it is orphaned, drop it without touching the database.
            if ((bool?)a["orphaned"] ?? false)
            {
                // The table of a database that no longer exists still has its fields registered, and
                // Crystal refuses to drop it while a link references them. Drop the links first.
                DropLinksTo(ras, table.Alias);
                ras.Db.RemoveTable(table.Alias);
                return new JObject { ["table"] = table.Alias, ["action"] = "removed", ["orphaned"] = true };
            }
            var forms = table.DataFields.Cast<DD.ISCRField>().Select(f => f.FormulaForm).ToList();
            var removed = GuardUsage(main, Sub(a), ras, forms, $"Table '{table.Alias}'", force);
            // Unlike formulas, Crystal refuses to drop a table while objects are bound to it, so delete them first.
            foreach (var name in removed.Values<string>())
                ras.ReportDef.ReportObjectController.Remove(ras.Object(name));
            // A link of the main report to a field of this table keeps it alive too: drop those links
            // (and the hidden parameters behind them) when the caller forces the removal.
            if (force)
            {
                // Only the links that use a field of THIS table are dropped, and on the side that
                // belongs to the scope being changed: the link's main side belongs to the main
                // report and its subreport side to the subreport, and both can name the same
                // table (each subreport has its own copy). Dropping a live link because the main
                // side names the same field would break the subreport that uses it.
                bool subScope = !string.IsNullOrWhiteSpace(Sub(a));
                foreach (var grp in SubreportLinksUsing(main, null, null).GroupBy(x => x.Subreport))
                {
                    var drop = grp.Where(x => LinkUsesField(x.Link, forms, subScope)).Select(x => x.Link).ToList();
                    if (drop.Count > 0) DropSubreportLinks(main, grp.Key, drop);
                }
            }
            try
            {
                ras.Db.RemoveTable(table.Alias);
            }
            catch (System.Runtime.InteropServices.COMException) when (force)
            {
                // Crystal keeps the table while a link still points at its fields (the designer
                // derives the links from the joins). Drop those links and try again: emptying the
                // table's fields instead would wipe the rest of the data definition.
                DropLinksTo(ras, table.Alias);
                ras.Db.RemoveTable(table.Alias);
            }
            return new JObject { ["table"] = table.Alias, ["action"] = "removed", ["removed_objects"] = removed };
        });

        /// <summary>Removes every link (and join) that points at the given table.</summary>
        private static void DropLinksTo(Ras ras, string alias)
        {
            var db = ras.Db.Database;
            for (int i = db.TableJoins.Count - 1; i >= 0; i--)
            {
                var j = (DD.TableJoin)db.TableJoins[i];
                if (Eq(j.SourceTableAlias, alias) || Eq(j.TargetTableAlias, alias))
                    db.TableJoins.Remove(i);
            }
            for (int i = db.TableLinks.Count - 1; i >= 0; i--)
            {
                var l = (DD.TableLink)db.TableLinks[i];
                if (Eq(l.SourceTableAlias, alias) || Eq(l.TargetTableAlias, alias))
                    db.TableLinks.Remove(i);
            }
        }

        /// <summary>
        /// Removes a column from the model of a table. Needed when a column is a reserved word in the
        /// database (e.g. ODCI.Import / ODCI.Export in SAP Business One on HANA): Crystal generates
        /// the SQL without quoting them and the query fails with "invalid column name".
        /// </summary>
        private static JToken RemoveTableField(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var alias = (string)a["table"];
            var field = (string)a["field"];
            var table = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias))
                        ?? throw new ToolError($"Table '{alias}' not found.");
            int idx = -1;
            for (int i = 0; i < table.DataFields.Count; i++)
                if (Eq(((DD.ISCRField)table.DataFields[i]).Name, field)) { idx = i; break; }
            if (idx < 0) throw new ToolError($"Field '{field}' not found in table '{alias}'.");

            var forms = new[] { "{" + alias + "." + field + "}" };
            var removed = GuardUsage(main, Sub(a), ras, forms, $"Field '{alias}.{field}'", (bool?)a["force"] ?? false);
            foreach (var name in removed.Values<string>())
                ras.ReportDef.ReportObjectController.Remove(ras.Object(name));

            // Remove the column from the model in place: setting the table location again would
            // read the schema and bring it back.
            table.DataFields.Remove(idx);
            return new JObject { ["table"] = alias, ["field"] = field, ["action"] = "removed", ["removed_objects"] = removed };
        });

        private static JToken AddTable(JObject a)
        {
            var logon = ReportIO.GetLogon(a);
            if (string.IsNullOrEmpty(logon.Server) || string.IsNullOrEmpty(logon.Database))
                throw new ToolError("Give both server and database (directly or via connection).");

            // "Table" or "schema.Table"; the schema defaults to dbo.
            var parts = ((string)a["table"] ?? "").Trim().Split('.');
            if (parts.Length > 2 || parts.Any(string.IsNullOrWhiteSpace))
                throw new ToolError("table must be 'Table' or 'schema.Table', e.g. dbo.Orders.");
            var name = parts.Last();
            var schema = parts.Length == 2 ? parts[0] : "dbo";
            var alias = string.IsNullOrWhiteSpace((string)a["alias"]) ? name : ((string)a["alias"]).Trim();
            var provider = string.IsNullOrWhiteSpace((string)a["provider"]) ? "MSOLEDBSQL" : ((string)a["provider"]).Trim();

            // A SQL command table: the report uses the result of the query as its data source.
            // Useful to read from a table with columns that are reserved words in the database
            // (Crystal writes the SQL without quoting them) or to filter in the database.
            var sql = ((string)a["sql"] ?? "").Trim();

            return Edit(a, main => AddTable(Ras.For(main, Sub(a)), logon, name, schema, alias, provider, (string)a["copy_connection_from"], main, sql));
        }

        /// <summary>Finds a table of the main report by alias (used to copy a connection into a subreport).</summary>
        private static DD.Table MainTable(E.ReportDocument main, string alias) =>
            Ras.For(main, null).Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias));

        private static JObject AddTable(Ras ras, ReportIO.Logon logon, string name, string schema, string alias, string provider, string copyFrom, E.ReportDocument main, string sql = "")
        {
            var existing = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias));
            if (existing != null)
                throw new ToolError($"The report already has a table with alias '{existing.Alias}'. Pass another 'alias', or use set_datasource to repoint it.");

            DD.ConnectionInfo ci;
            if (!string.IsNullOrWhiteSpace(copyFrom))
            {
                // Reuse the connection of an existing table verbatim. Needed for databases Crystal can only
                // reach through the driver already stored in the report (e.g. ODBC/RDO to SAP HANA, which
                // has no OLE DB provider, so the OLE DB path below cannot work).
                var source = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, copyFrom))
                             ?? MainTable(main, copyFrom)
                             ?? throw new ToolError($"No table with alias '{copyFrom}' to copy the connection from.");
                ci = source.ConnectionInfo;
                if (ci == null) throw new ToolError($"Table '{copyFrom}' has no connection information to copy.");
                // The copy is shared with the source table; give it its own bag before changing anything.
                ci = new DD.ConnectionInfo
                {
                    Kind = ci.Kind,
                    Attributes = new DD.PropertyBag(),
                    UserName = ci.UserName,
                    Password = ci.Password,
                };
                foreach (var k in source.ConnectionInfo.Attributes.PropertyIDs.Cast<string>())
                    ci.Attributes[k] = source.ConnectionInfo.Attributes[k];
                var lp = Prop2(ci.Attributes, "QE_LogonProperties") as DD.PropertyBag;
                if (lp != null)
                {
                    var newLp = new DD.PropertyBag();
                    foreach (var k in lp.PropertyIDs.Cast<string>()) newLp[k] = lp[k];
                    ci.Attributes["QE_LogonProperties"] = newLp;
                }
                // The copied connection string still names the old server; point it at the target one.
                var copiedLp = Prop2(ci.Attributes, "QE_LogonProperties") as DD.PropertyBag;
                if (!string.IsNullOrEmpty(logon.Server) || !string.IsNullOrEmpty(logon.Database))
                {
                    var cs = Prop(copiedLp, "Connection String") as string;
                    if (!string.IsNullOrEmpty(cs))
                    {
                        if (!string.IsNullOrEmpty(logon.Database))
                            cs = System.Text.RegularExpressions.Regex.Replace(cs, @"(?i)(DATABASE|Initial Catalog)\s*=\s*[^;]*", "DATABASE=" + logon.Database);
                        if (!string.IsNullOrEmpty(logon.Server))
                            cs = System.Text.RegularExpressions.Regex.Replace(cs, @"(?i)(SERVERNODE|SERVER|Data Source)\s*=\s*[^;]*", "SERVERNODE=" + logon.Server);
                        SetExisting(copiedLp, cs, "Connection String");
                        ci.Attributes["QE_ODBCConnectionString"] = cs;
                    }
                }
                if (logon.HasCredentials || !string.IsNullOrEmpty(logon.Server)) ApplyLogonToConnection(ci, logon);
            }
            else
            {
                // Without the crdb_ado attributes Crystal fails with "Failed to load database information".
                var integrated = logon.Integrated || string.IsNullOrEmpty(logon.User);
                var lp = new DD.PropertyBag
                {
                    ["Provider"] = provider,
                    ["Data Source"] = logon.Server,
                    ["Initial Catalog"] = logon.Database,
                    ["Integrated Security"] = integrated,
                    ["Use DSN Default Properties"] = false,
                };
                ci = new DD.ConnectionInfo
                {
                    Kind = DD.CrConnectionInfoKindEnum.crConnectionInfoKindCRQE,
                    Attributes = new DD.PropertyBag
                    {
                        ["Database DLL"] = "crdb_ado.dll",
                        ["QE_DatabaseType"] = "OLE DB (ADO)",
                        ["QE_ServerDescription"] = logon.Server,
                        ["QE_DatabaseName"] = logon.Database,
                        ["QE_SQLDB"] = true,
                        ["SSO Enabled"] = false,
                        ["QE_LogonProperties"] = lp,
                    }
                };
                if (!integrated) ApplyCredentials(ci, logon);
            }

            var table = new DD.Table
            {
                Name = name,
                Alias = alias,
                QualifiedName = string.IsNullOrWhiteSpace(copyFrom)
                    ? $"{logon.Database}.{schema}.{name}"
                    : $"{logon.Database}.{name}",
                ConnectionInfo = ci
            };
            if (!string.IsNullOrWhiteSpace(sql))
            {
                // A SQL command table: its columns are the ones the query returns.
                var cmd = new DD.CommandTable
                {
                    Name = alias,
                    Alias = alias,
                    CommandText = sql,
                    ConnectionInfo = ci,
                };
                try
                {
                    ras.Db.AddTable(cmd, null);
                }
                catch (System.Runtime.InteropServices.COMException ex)
                {
                    throw new ToolError($"Crystal could not add the SQL command table: {ex.Message.Trim()}");
                }
                var addedCmd = ras.Db.Database.Tables.Cast<DD.Table>().First(t => Eq(t.Alias, alias));
                return Compact(new JObject
                {
                    ["table"] = addedCmd.Alias,
                    ["command"] = true,
                    ["sql"] = sql,
                    ["server"] = logon.Server,
                    ["database"] = logon.Database,
                    ["fields"] = new JArray(addedCmd.DataFields.Cast<DD.ISCRField>().Select(f => $"{f.Name}:{f.Type}")),
                });
            }
            try
            {
                // Crystal connects here and reads the column list into DataFields.
                ras.Db.AddTable(table, null);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                var hint = Eq(provider, "SQLOLEDB")
                    ? " The legacy SQLOLEDB provider cannot reach LocalDB or TLS 1.2-only servers; use MSOLEDBSQL."
                    : $" Check that {schema}.{name} exists in {logon.Database} on {logon.Server}, the credentials, and that the '{provider}' OLE DB provider is installed.";
                throw new ToolError($"Crystal could not add the table: {ex.Message.Trim()}{hint}");
            }

            var added = ras.Db.Database.Tables.Cast<DD.Table>().First(t => Eq(t.Alias, alias));
            return Compact(new JObject
            {
                ["table"] = added.Alias,
                ["qualified"] = added.QualifiedName,
                ["server"] = logon.Server,
                ["database"] = logon.Database,
                ["provider"] = string.IsNullOrWhiteSpace(copyFrom) ? provider : null,
                ["copied_connection_from"] = string.IsNullOrWhiteSpace(copyFrom) ? null : copyFrom,
                ["fields"] = new JArray(added.DataFields.Cast<DD.ISCRField>().Select(f => $"{f.FormulaForm}:{f.Type.ToString().Replace("crFieldValueType", "").Replace("Field", "")}")),
                ["note"] = ras.Db.Database.Tables.Count > 1 ? "The table is not linked to the other tables (Crystal will cross-join them)." : null,
            });
        }

        /// <summary>Applies the logon (server/database/credentials) to a connection, keeping its driver.</summary>
        private static void ApplyLogonToConnection(DD.ConnectionInfo ci, ReportIO.Logon l)
        {
            if (ci == null || l == null) return;
            var attrs = ci.Attributes;
            var lp = Prop2(attrs, "QE_LogonProperties") as DD.PropertyBag;
            if (!string.IsNullOrEmpty(l.Server))
            {
                attrs["QE_ServerDescription"] = l.Server;
                SetExisting(lp, l.Server, "Data Source", "Server");
            }
            if (!string.IsNullOrEmpty(l.Database))
            {
                attrs["QE_DatabaseName"] = l.Database;
                SetExisting(lp, l.Database, "Initial Catalog", "Database");
            }
            ApplyCredentials(ci, l);
        }

        /// <summary>
        /// Replaces a table by a SQL command table with the same alias. The report keeps every
        /// {Table.Field} reference, so a view of the previous ERP can be migrated to a query over
        /// the new database without touching the formulas, the objects and the groups.
        /// </summary>
        private static JToken ReplaceTableWithSql(JObject a) => Edit(a, main =>
        {
            var logon = ReportIO.GetLogon(a);
            var ras = Ras.For(main, Sub(a));
            var alias = (string)a["table"];
            var target = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias))
                         ?? throw new ToolError($"Table '{alias}' not found.");

            // The command table takes over the alias of the table it replaces.
            // It must NOT have a qualified name: a SQL command is not a table of the database, and
            // Crystal rejects the report with "Invalid database argument" when it has one.
            // The connection is copied into a new object (like add_table does): sharing the
            // connection of the replaced table leaves Crystal with a broken connection and
            // the export fails with "Could not connect to the database".
            var src = target.ConnectionInfo;
            DD.ConnectionInfo ci = src;
            if (src != null)
            {
                ci = new DD.ConnectionInfo
                {
                    Kind = src.Kind,
                    Attributes = new DD.PropertyBag(),
                    UserName = src.UserName,
                    Password = src.Password,
                };
                foreach (var k in src.Attributes.PropertyIDs.Cast<string>()) ci.Attributes[k] = src.Attributes[k];
                var olp = Prop2(ci.Attributes, "QE_LogonProperties") as DD.PropertyBag;
                if (olp != null)
                {
                    var nlp = new DD.PropertyBag();
                    foreach (var k in olp.PropertyIDs.Cast<string>()) nlp[k] = olp[k];
                    ci.Attributes["QE_LogonProperties"] = nlp;
                }
            }
            var cmd = new DD.CommandTable
            {
                Name = target.Alias,
                Alias = target.Alias,
                CommandText = (string)a["sql"],
                ConnectionInfo = ci,
            };
            if (cmd.ConnectionInfo != null)
            {
                // The connection of the old table still names the old server (e.g. the SQL Server of
                // the previous ERP); rewrite it, or the query would run against the dead database.
                var attrs = cmd.ConnectionInfo.Attributes;
                var lp = Prop2(attrs, "QE_LogonProperties") as DD.PropertyBag;
                var connStr = (string)a["connection_string"];
                if (!string.IsNullOrWhiteSpace(connStr))
                {
                    SetExisting(lp, connStr, "Connection String");
                    attrs["QE_ODBCConnectionString"] = connStr;
                }
                if (!string.IsNullOrEmpty(logon.Server))
                {
                    attrs["QE_ServerDescription"] = logon.Server;
                    SetExisting(lp, logon.Server, "Data Source", "Server");
                }
                if (!string.IsNullOrEmpty(logon.Database))
                {
                    attrs["QE_DatabaseName"] = logon.Database;
                    SetExisting(lp, logon.Database, "Initial Catalog", "Database");
                }
                ApplyCredentials(cmd.ConnectionInfo, logon);
            }

            ras.Db.SetTableLocation(target, cmd);
            var added = ras.Db.Database.Tables.Cast<DD.Table>().First(t => Eq(t.Alias, alias));
            return Compact(new JObject
            {
                ["table"] = added.Alias,
                ["replaced"] = true,
                ["sql"] = (string)a["sql"],
                ["fields"] = new JArray(added.DataFields.Cast<DD.ISCRField>()
                    .Select(f => $"{f.Name}:{f.Type.ToString().Replace("crFieldValueType", "").Replace("Field", "")}")),
            });
        });

        private static JToken SetDatasource(JObject a) => Edit(a, main =>
        {
            var logon = ReportIO.GetLogon(a);
            if (string.IsNullOrEmpty(logon.Server) && string.IsNullOrEmpty(logon.Database))
                throw new ToolError("Give server and/or database (directly or via connection).");
            var alias = (string)a["table"];
            var scopes = Sub(a) != null ? new List<string> { Sub(a) } : new List<string> { null }.Concat(Ras.SubreportNames(main)).ToList();
            if (scopes.All(s => Ras.For(main, s).Db.Database.Tables.Count == 0))
                throw new ToolError("The report has no tables to repoint. Use add_table to add one.");

            var changed = new JArray();
            foreach (var scope in scopes)
            {
                var ras = Ras.For(main, scope);
                ras.Logon(logon);
                foreach (var t in ras.Db.Database.Tables.Cast<DD.Table>().ToList())
                {
                    if (!string.IsNullOrWhiteSpace(alias) && !Eq(t.Alias, alias)) continue;
                    var nt = (DD.Table)t.Clone(true);
                    var ci = nt.ConnectionInfo;
                    var attrs = ci.Attributes;
                    var lp = Prop2(attrs, "QE_LogonProperties") as DD.PropertyBag;
                    var oldDb = Prop(attrs, "QE_DatabaseName");

                    if (!string.IsNullOrEmpty(logon.Server))
                    {
                        attrs["QE_ServerDescription"] = logon.Server;
                        SetExisting(lp, logon.Server, "Data Source", "Server");
                    }
                    // The ODBC/RDO driver keeps the whole connection string in one property; when the
                    // report points at a different database the string has to be replaced, otherwise
                    // Crystal keeps using the old server (e.g. the SQL Server of the previous ERP).
                    var connStr = (string)a["connection_string"];
                    if (!string.IsNullOrWhiteSpace(connStr))
                    {
                        SetExisting(lp, connStr, "Connection String");
                        attrs["QE_ODBCConnectionString"] = connStr;
                    }
                    if (!string.IsNullOrEmpty(logon.Database))
                    {
                        attrs["QE_DatabaseName"] = logon.Database;
                        SetExisting(lp, logon.Database, "Initial Catalog", "Database");
                        // Qualified names look like OldDb.dbo.Table - point them at the new database.
                        // The database is the first segment, whatever it was called before (the old
                        // name is not always in QE_DatabaseName, e.g. with the ODBC/RDO driver).
                        if (!(nt is DD.CommandTable) && !string.IsNullOrEmpty(nt.QualifiedName))
                        {
                            var dot = nt.QualifiedName.IndexOf('.');
                            if (dot > 0) nt.QualifiedName = logon.Database + nt.QualifiedName.Substring(dot);
                        }
                    }
                    // Rename the table itself, e.g. to point a table of the previous ERP at its
                    // equivalent in the new one ({OldTable.X} -> {NewTable.X}).
                    // Arbitrary logon properties of the driver (null removes the key): e.g. to move the
                    // database from "Database" (SQL Server style) to "Initial Catalog" (ODBC) or to
                    // change the credentials stored in the report.
                    if (a["logon_properties"] is JObject lprops)
                    {
                        foreach (var p in lprops.Properties())
                        {
                            if (lp == null) break;
                            if (p.Value == null || p.Value.Type == JTokenType.Null) { try { lp.Remove(p.Name); } catch { } }
                            else lp[p.Name] = p.Value.ToString();
                        }
                    }
                    var renameTo = (string)a["rename_to"];
                    if (!string.IsNullOrWhiteSpace(renameTo))
                    {
                        if (nt is DD.CommandTable)
                            throw new ToolError($"Table '{t.Alias}' is a SQL command and cannot be renamed.");
                        var newName = renameTo.Trim();
                        var clash = ras.Db.Database.Tables.Cast<DD.Table>().FirstOrDefault(x => Eq(x.Alias, newName));
                        if (clash != null)
                            throw new ToolError($"The report already has a table with alias '{newName}'.");
                        nt.Name = newName;
                        nt.Alias = newName;
                        nt.QualifiedName = logon.Database + "." + newName;
                    }
                    // Point the table at another object of the database (a view, for instance) without
                    // touching its alias: the {Alias.Column} references of the report keep working.
                    var qualified = (string)a["qualified_name"];
                    if (!string.IsNullOrWhiteSpace(qualified))
                    {
                        if (nt is DD.CommandTable)
                            throw new ToolError($"Table '{t.Alias}' is a SQL command and has no qualified name.");
                        nt.QualifiedName = qualified.Trim();
                    }
                    var provider = (string)a["provider"];
                    if (!string.IsNullOrWhiteSpace(provider))
                    {
                        if (lp == null || !lp.PropertyIDs.Cast<string>().Any(k => Eq(k, "Provider")))
                            throw new ToolError($"Table '{t.Alias}' is not an OLE DB connection; 'provider' cannot be set.");
                        SetExisting(lp, provider, "Provider");
                    }
                    if (logon.IntegratedSpecified)
                    {
                        // Stored as a Boolean or as the string "True"/"False"; SetExisting keeps whichever it is.
                        SetExisting(lp, logon.Integrated ? "True" : "False", "Integrated Security");
                        if (logon.Integrated) { ci.UserName = ""; ci.Password = ""; }
                    }
                    ApplyCredentials(ci, logon);
                    nt.ConnectionInfo = ci;
                    ras.Db.SetTableLocation(t, nt);
                    changed.Add((scope == null ? "" : scope + "::") + t.Alias);
                }
            }
            return new JObject { ["tables"] = changed, ["server"] = logon.Server, ["database"] = logon.Database, ["provider"] = (string)a["provider"] };
        });

        private static void SetExisting(DD.PropertyBag bag, object value, params string[] keys)
        {
            if (bag == null) return;
            var ids = bag.PropertyIDs.Cast<string>().ToList();
            var hit = false;
            foreach (var k in keys)
            {
                var id = ids.FirstOrDefault(x => Eq(x, k));
                if (id == null) continue;
                // Keep the stored type: e.g. Integrated Security is a Boolean in reports saved by the designer.
                bag[id] = bag[id] is bool && value is string s && bool.TryParse(s, out var b) ? b : value;
                hit = true;
            }
            if (!hit) bag[keys[0]] = value;
        }

        /// <summary>
        /// The ODBC (RDO) driver takes the database from the "Initial Catalog" logon property.
        /// The reports of the previous ERP (SQL Server) store "Database" and "Database DLL" instead:
        /// with that key Crystal opens the session of a SQL command table without a database and the
        /// connection fails with "Invalid database argument", so the ODBC key is added and the
        /// SQL Server one removed.
        /// </summary>
        private static void FixOdbcDatabase(DD.PropertyBag lp, string database)
        {
            if (lp == null || string.IsNullOrEmpty(database)) return;
            var ids = lp.PropertyIDs.Cast<string>().ToList();
            if (!ids.Any(k => Eq(k, "Database"))) return;          // nothing to fix
            if (!ids.Any(k => Eq(k, "Initial Catalog"))) lp["Initial Catalog"] = database;
            foreach (var k in ids.Where(k => Eq(k, "Database") || Eq(k, "Database DLL")).ToList())
                try { lp.Remove(k); } catch { lp[k] = ""; }
        }

        private static void ApplyCredentials(DD.ConnectionInfo ci, ReportIO.Logon l)
        {
            if (ci == null || l == null) return;
            if (!string.IsNullOrEmpty(l.Database))
                FixOdbcDatabase(Prop2(ci.Attributes, "QE_LogonProperties") as DD.PropertyBag, l.Database);
            if (l.Integrated || string.IsNullOrEmpty(l.User)) return;
            ci.UserName = l.User;
            ci.Password = l.Password ?? "";
            // The credentials go in the connection string (the working reports of SAP Business One
            // keep them there): the logon properties of a report saved by the designer do not keep
            // the password, and a SQL command table is opened with the stored ones.
            // Los informes del ERP antiguo (SQL Server) guardaban "Trusted_Connection=True",
            // es decir, autenticacion de Windows. Ese atributo no existe en los drivers ODBC
            // de SAP B1 y hace que la conexion falle con "No se pudo conectar con la base de
            // datos": hay que desactivarlo en cuanto se dan usuario y clave.
            var attrs = ci.Attributes;
            var lp = Prop2(attrs, "QE_LogonProperties") as DD.PropertyBag;
            SetExisting(lp, "0", "Trusted_Connection");
        }

        // ---------- layout: engine ----------

        private static JToken SetText(JObject a) => Edit(a, main =>
        {
            var rd = ReportIO.Scope(main, Sub(a));
            var obj = EngineObject(rd, (string)a["object"]);
            if (!(obj is E.TextObject t)) throw new ToolError($"'{obj.Name}' is a {obj.Kind}, not a text object.");
            var old = t.Text;
            t.Text = (string)a["text"] ?? "";
            return new JObject { ["object"] = obj.Name, ["old_text"] = old };
        });

        private static JToken SetObjectProps(JObject a) => Edit(a, main =>
        {
            var rd = ReportIO.Scope(main, Sub(a));
            var obj = EngineObject(rd, (string)a["object"]);
            var done = new JArray();

            if (a["left"] != null) { obj.Left = (int)a["left"]; done.Add("left"); }
            if (a["top"] != null) { obj.Top = (int)a["top"]; done.Add("top"); }
            if (a["width"] != null) { obj.Width = (int)a["width"]; done.Add("width"); }
            if (a["height"] != null) { obj.Height = (int)a["height"]; done.Add("height"); }

            bool fontChange = a["font_name"] != null || a["font_size"] != null || a["bold"] != null || a["italic"] != null || a["underline"] != null;
            if (fontChange || a["color"] != null)
            {
                Font current;
                switch (obj)
                {
                    case E.TextObject t: current = t.Font; break;
                    case E.FieldObject f: current = f.Font; break;
                    default: throw new ToolError($"Font/color can only be set on text or field objects ('{obj.Name}' is {obj.Kind}).");
                }
                if (fontChange)
                {
                    var style = current.Style;
                    style = Toggle(style, FontStyle.Bold, (bool?)a["bold"]);
                    style = Toggle(style, FontStyle.Italic, (bool?)a["italic"]);
                    style = Toggle(style, FontStyle.Underline, (bool?)a["underline"]);
                    var font = new Font((string)a["font_name"] ?? current.Name, (float?)a["font_size"] ?? current.SizeInPoints, style, GraphicsUnit.Point);
                    if (obj is E.TextObject t2) t2.ApplyFont(font); else ((E.FieldObject)obj).ApplyFont(font);
                    done.Add("font");
                }
                if (a["color"] != null)
                {
                    var color = ColorTranslator.FromHtml((string)a["color"]);
                    if (obj is E.TextObject t3) t3.Color = color; else ((E.FieldObject)obj).Color = color;
                    done.Add("color");
                }
            }

            var fmt = obj.ObjectFormat;
            if (a["align"] != null)
            {
                switch (((string)a["align"]).ToLowerInvariant())
                {
                    case "left": fmt.HorizontalAlignment = Alignment.LeftAlign; break;
                    case "center": fmt.HorizontalAlignment = Alignment.HorizontalCenterAlign; break;
                    case "right": fmt.HorizontalAlignment = Alignment.RightAlign; break;
                    case "justified": fmt.HorizontalAlignment = Alignment.Justified; break;
                    default: fmt.HorizontalAlignment = Alignment.DefaultAlign; break;
                }
                done.Add("align");
            }
            if (a["suppress"] != null) { fmt.EnableSuppress = (bool)a["suppress"]; done.Add("suppress"); }
            if (a["can_grow"] != null) { fmt.EnableCanGrow = (bool)a["can_grow"]; done.Add("can_grow"); }
            ApplyDrawingProps(obj, a, done);

            if (done.Count == 0) throw new ToolError("Nothing to change: pass at least one property.");
            return new JObject { ["object"] = obj.Name, ["changed"] = done, ["now"] = DescribeObject(obj) };
        });

        private static FontStyle Toggle(FontStyle style, FontStyle flag, bool? on) =>
            on == null ? style : on.Value ? style | flag : style & ~flag;

        private static JToken SetSectionProps(JObject a) => Edit(a, main =>
        {
            var rd = ReportIO.Scope(main, Sub(a));
            var name = (string)a["section"];
            var s = rd.ReportDefinition.Sections.Cast<E.Section>().FirstOrDefault(x => Eq(x.Name, name))
                    ?? throw new ToolError($"Section '{name}' not found. Sections: " +
                                           string.Join(", ", rd.ReportDefinition.Sections.Cast<E.Section>().Select(x => x.Name)));
            var done = new JArray();
            var f = s.SectionFormat;
            if (a["height"] != null) { s.Height = (int)a["height"]; done.Add("height"); }
            if (a["suppress"] != null) { f.EnableSuppress = (bool)a["suppress"]; done.Add("suppress"); }
            if (a["new_page_before"] != null) { f.EnableNewPageBefore = (bool)a["new_page_before"]; done.Add("new_page_before"); }
            if (a["new_page_after"] != null) { f.EnableNewPageAfter = (bool)a["new_page_after"]; done.Add("new_page_after"); }
            if (a["keep_together"] != null) { f.EnableKeepTogether = (bool)a["keep_together"]; done.Add("keep_together"); }
            if (a["background_color"] != null)
            {
                var c = (string)a["background_color"];
                f.BackgroundColor = string.IsNullOrWhiteSpace(c) ? Color.Empty : ColorTranslator.FromHtml(c);
                done.Add("background_color");
            }
            if (done.Count == 0) throw new ToolError("Nothing to change: pass at least one property.");
            return new JObject { ["section"] = s.Name, ["changed"] = done };
        });

        // ---------- layout: RAS (structural) ----------

        private static JToken AddTextObject(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var section = ras.Section((string)a["section"]);

            var element = new RD.ParagraphTextElement { Text = (string)a["text"] ?? "", Kind = RD.CrParagraphElementKindEnum.crParagraphElementKindText };
            var elements = new RD.ParagraphElements();
            elements.Add(element);
            var paragraphs = new RD.Paragraphs();
            paragraphs.Add(new RD.Paragraph { ParagraphElements = elements });

            var obj = new RD.TextObject { Paragraphs = paragraphs };
            Place(obj, a);
            return AddObject(ras, obj, section);
        });

        private static JToken AddFieldObject(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var section = ras.Section((string)a["section"]);
            var (source, type, via) = FieldSource(ras, (string)a["field"]);
            // Crystal's default for a new field. Without an explicit FontColor the engine's FieldObject.Font/Color
            // throw NullReferenceException until the report is reloaded, which breaks later edits in a batch_edit.
            var obj = new RD.FieldObject
            {
                DataSourceName = source,
                FieldValueType = type,
                FontColor = new RD.FontColor { Font = new RD.Font { Name = "Arial", Size = 10 }, Color = 0 }
            };
            Place(obj, a);
            var res = AddObject(ras, obj, section);
            res["field"] = via?.Item1 ?? source;
            if (via != null) { res["via_formula"] = source; res["note"] = via.Item2; }
            return res;
        });

        // ---------- special fields ----------

        /// <summary>Crystal's special fields: name as written in formulas and field objects → value type.</summary>
        private static readonly Dictionary<string, DD.CrFieldValueTypeEnum> SpecialFields =
            new Dictionary<string, DD.CrFieldValueTypeEnum>(StringComparer.OrdinalIgnoreCase)
            {
                ["RecordNumber"] = DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField,
                ["GroupNumber"] = DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField,
                ["PageNumber"] = DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField,
                ["TotalPageCount"] = DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField,
                ["PageNofM"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["PrintDate"] = DD.CrFieldValueTypeEnum.crFieldValueTypeDateField,
                ["PrintTime"] = DD.CrFieldValueTypeEnum.crFieldValueTypeTimeField,
                ["ModificationDate"] = DD.CrFieldValueTypeEnum.crFieldValueTypeDateField,
                ["ModificationTime"] = DD.CrFieldValueTypeEnum.crFieldValueTypeTimeField,
                ["DataDate"] = DD.CrFieldValueTypeEnum.crFieldValueTypeDateField,
                ["DataTime"] = DD.CrFieldValueTypeEnum.crFieldValueTypeTimeField,
                ["ReportTitle"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["ReportComments"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["FileName"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["FileAuthor"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["FileCreationDate"] = DD.CrFieldValueTypeEnum.crFieldValueTypeDateField,
                ["RecordSelection"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
                ["GroupSelection"] = DD.CrFieldValueTypeEnum.crFieldValueTypeStringField,
            };

        /// <summary>The canonical special field name for "RecordNumber" / "{RecordNumber}" (any case), or null.</summary>
        internal static string SpecialField(string name)
        {
            var n = Norm(name, null);
            return n != null && SpecialFields.ContainsKey(n) ? SpecialFields.Keys.First(k => Eq(k, n)) : null;
        }

        /// <summary>
        /// What a field object or embedded field binds to: the formula form of a database field, formula, parameter...,
        /// or the bare name of a special field. A running total is bound through a formula of the same name
        /// (created when missing): field objects bound to a running total created through RAS make the report
        /// unsaveable ("No error" from SaveAs). via = (running total, note) in that case.
        /// </summary>
        private static (string Source, DD.CrFieldValueTypeEnum Type, Tuple<string, string> Via) FieldSource(Ras ras, string field)
        {
            if (string.IsNullOrWhiteSpace(field)) throw new ToolError("field is required.");
            var special = SpecialField(field);
            if (special != null) return (special, SpecialFields[special], null);

            var f = ras.Field(field);
            if (f.Kind != DD.CrFieldKindEnum.crFieldKindRunningTotalField) return (f.FormulaForm, f.Type, null);

            var wrapper = RunningTotalFormula(ras, f);
            return (wrapper.FormulaForm, wrapper.Type, Tuple.Create(f.FormulaForm,
                $"Bound through formula {wrapper.FormulaForm} (= {f.FormulaForm}); the runtime cannot save field objects bound to a running total directly."));
        }

        /// <summary>The formula {@Name} whose text is {#Name}; created when missing.</summary>
        private static DD.ISCRField RunningTotalFormula(Ras ras, DD.ISCRField rt)
        {
            DD.ISCRField Find() => ras.DataDef.DataDefinition.FormulaFields.Cast<DD.ISCRField>().FirstOrDefault(x => Eq(x.Name, rt.Name));
            var existing = Find();
            if (existing == null)
            {
                ras.DataDef.FormulaFieldController.Add(new DD.FormulaField { Name = rt.Name, Text = rt.FormulaForm, Syntax = DD.CrFormulaSyntaxEnum.crFormulaSyntaxCrystal });
                return Find();
            }
            if (!Eq(((DD.FormulaField)existing).Text, rt.FormulaForm))
                throw new ToolError($"Running totals are placed through a formula {{@{rt.Name}}} = {rt.FormulaForm}, but a formula {{@{rt.Name}}} with other text exists. " +
                                    $"Create one yourself (set_formula with text {rt.FormulaForm}) and place that.");
            return existing;
        }

        // ---------- text with embedded fields ----------

        private static readonly System.Text.RegularExpressions.Regex Placeholder = new System.Text.RegularExpressions.Regex(@"\{[^{}]+\}");

        /// <summary>Splits "Shift : {Table.Shift}" into text and field paragraph elements.</summary>
        private static RD.ParagraphElements TextElements(Ras ras, string text, RD.FontColor font, JArray fields)
        {
            var elements = new RD.ParagraphElements();
            void AddText(string s)
            {
                if (s.Length == 0) return;
                var t = new RD.ParagraphTextElement { Text = s, Kind = RD.CrParagraphElementKindEnum.crParagraphElementKindText };
                if (font != null) t.FontColor = font.Clone(true);
                elements.Add(t);
            }
            int pos = 0;
            foreach (System.Text.RegularExpressions.Match m in Placeholder.Matches(text))
            {
                AddText(text.Substring(pos, m.Index - pos));
                var (source, _, _) = FieldSource(ras, m.Value);
                var f = new RD.ParagraphFieldElement { DataSource = source, Kind = RD.CrParagraphElementKindEnum.crParagraphElementKindField };
                if (font != null) f.FontColor = font.Clone(true);
                elements.Add(f);
                fields.Add(source);
                pos = m.Index + m.Length;
            }
            AddText(text.Substring(pos));
            return elements;
        }

        private static JToken SetTextWithFields(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var text = (string)a["text"] ?? throw new ToolError("text is required.");
            var fields = new JArray();
            var name = (string)a["object"];

            if (!string.IsNullOrWhiteSpace(name))
            {
                if (!(ras.Object(name) is RD.TextObject old)) throw new ToolError($"'{name}' is not a text object.");
                var clone = (RD.TextObject)old.Clone(true);
                // Keep the first paragraph (alignment, indents) and the font of its first element.
                var first = clone.Paragraphs.Count > 0 ? (RD.Paragraph)clone.Paragraphs[0] : new RD.Paragraph();
                var font = first.ParagraphElements?.Cast<RD.ISCRParagraphElement>().Select(e => e.FontColor).FirstOrDefault(fc => fc != null) ?? clone.FontColor;
                first.ParagraphElements = TextElements(ras, text, font, fields);
                var paragraphs = new RD.Paragraphs();
                paragraphs.Add(first);
                clone.Paragraphs = paragraphs;
                ras.ReportDef.ReportObjectController.Modify(old, clone);
                return new JObject { ["object"] = old.Name, ["action"] = "updated", ["text"] = text, ["fields"] = fields };
            }

            if (string.IsNullOrWhiteSpace((string)a["section"]) || a["left"] == null || a["top"] == null || a["width"] == null || a["height"] == null)
                throw new ToolError("To create a new text object give section, left, top, width and height (or give object to change an existing one).");
            var section = ras.Section((string)a["section"]);
            var ps = new RD.Paragraphs();
            ps.Add(new RD.Paragraph { ParagraphElements = TextElements(ras, text, null, fields) });
            var obj = new RD.TextObject { Paragraphs = ps };
            Place(obj, a);
            var res = AddObject(ras, obj, section);
            res["text"] = text;
            res["fields"] = fields;
            return res;
        });

        private static void Place(RD.ISCRReportObject obj, JObject a)
        {
            obj.Left = (int)a["left"];
            obj.Top = (int)a["top"];
            obj.Width = (int)a["width"];
            obj.Height = (int)a["height"];
            var name = (string)a["name"];
            if (!string.IsNullOrWhiteSpace(name)) obj.Name = name;
        }

        private static JObject AddObject(Ras ras, RD.ISCRReportObject obj, RD.Section section)
        {
            var before = new HashSet<string>(ras.Objects().Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
            ras.ReportDef.ReportObjectController.Add(obj, section, -1);
            var added = ras.Objects().Select(o => o.Name).Where(n => !before.Contains(n)).ToList();
            return new JObject { ["object"] = added.FirstOrDefault() ?? obj.Name, ["section"] = section.Name, ["action"] = "added" };
        }

        private static JToken DeleteObject(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var obj = ras.Object((string)a["object"]);
            // A subreport object is never removed: Crystal crashes natively (exit 116) while the
            // document is closed after a subreport object goes away (AccessViolationException in
            // ReportClientDocument.Close), and the crash happens after the file was saved, so the
            // report on disk is left in a state the designer then has to repair. Instead the
            // subreport is EMPTIED: its selection, groups, sorts, formulas, objects and tables go
            // away, so it prints nothing and its queries are no longer run, and the object stays as
            // a harmless placeholder.
            if (obj is RD.SubreportObject so && !string.IsNullOrEmpty(so.SubreportName))
            {
                JArray emptied = new JArray();
                string note = null;
                try
                {
                    var res = EmptySubreport(main, so.SubreportName);
                    emptied = (JArray)res["removed"];
                    var failed = (JArray)res["failed"];
                    if (failed.Count > 0) note = "Some tables of the subreport could not be dropped: " + string.Join(" | ", failed.Select(x => x.ToString()));
                }
                catch (Exception ex) { note = "The subreport could not be emptied (" + ex.Message + ")."; }
                var o = new JObject
                {
                    ["object"] = obj.Name,
                    ["action"] = "emptied",
                    ["removed_tables"] = emptied,
                    ["note"] = "A subreport object cannot be removed safely (Crystal crashes when the report is closed), so the subreport was emptied instead: it prints nothing and its queries are no longer run.",
                };
                if (note != null)
                    o["warning"] = note + " To empty it completely, delete its objects (delete_object), its groups (delete_group), its running totals " +
                                     "(delete_running_total), its formulas (delete_formula) and finally its tables (remove_table).";
                return o;
            }
            ras.ReportDef.ReportObjectController.Remove(obj);
            return new JObject { ["object"] = obj.Name, ["action"] = "deleted" };
        });
    }
}

