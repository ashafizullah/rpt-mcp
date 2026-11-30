using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using E = CrystalDecisions.CrystalReports.Engine;
using DD = CrystalDecisions.ReportAppServer.DataDefModel;
using RD = CrystalDecisions.ReportAppServer.ReportDefModel;

namespace RptMcp
{
    /// <summary>Inserting subreports and linking them to the main report.</summary>
    internal static partial class ReportTools
    {
        private static List<string> SubreportNames(E.ReportDocument main) =>
            main.ReportClientDocument.SubreportController.GetSubreportNames().Cast<string>().ToList();

        /// <summary>
        /// The links of the main report that use a field of the given table (or every link when
        /// tableAlias is null). Crystal keeps a table alive while a link uses one of its fields, so
        /// the table cannot be removed - nor the subreport object that links to it - before the
        /// links are gone.
        /// </summary>
        private static List<(string Subreport, RD.SubreportLink Link)> SubreportLinksUsing(
            E.ReportDocument main, string scope, string tableAlias)
        {
            var found = new List<(string, RD.SubreportLink)>();
            try
            {
                foreach (var name in SubreportNames(main))
                {
                    if (!string.IsNullOrEmpty(scope) && !Eq(name, scope)) continue;
                    foreach (var l in main.ReportClientDocument.SubreportController.GetSubreportLinks(name).Cast<RD.SubreportLink>())
                    {
                        var f = l.SubreportFieldName ?? "";
                        if (tableAlias == null || f.IndexOf(tableAlias + ".", StringComparison.OrdinalIgnoreCase) >= 0)
                            found.Add((name, l));
                    }
                }
            }
            catch { /* the link list may be broken; the caller decides what to do */ }
            return found;
        }

        /// <summary>
        /// True when the link uses a field of the given table on the side that belongs to the scope
        /// being checked: a link to a subreport uses a field of the MAIN report on one side and a
        /// field of the SUBREPORT on the other. Both sides can carry the same table alias (each
        /// subreport has its own copy of the tables), so only the side of the scope counts.
        /// </summary>
        private static bool LinkUsesField(RD.SubreportLink link, ICollection<string> forms, bool subreportSide)
        {
            var name = subreportSide ? link.SubreportFieldName : link.MainReportFieldName;
            return forms.Any(f => (name ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>The text a RAS object prints (its paragraphs, or the field it shows).</summary>
        private static string RdText(RD.ISCRReportObject obj)
        {
            if (obj is RD.TextObject t && t.Paragraphs != null)
                return string.Join(" ", t.Paragraphs.Cast<RD.Paragraph>()
                    .SelectMany(p => p.ParagraphElements == null
                        ? Enumerable.Empty<RD.ISCRParagraphElement>()
                        : p.ParagraphElements.Cast<RD.ISCRParagraphElement>())
                    .Select(e => (e as RD.ParagraphTextElement)?.Text ?? "")
                    .Where(s => !string.IsNullOrEmpty(s)));
            if (obj is RD.FieldObject f) return f.DataSourceName ?? "";
            return "";
        }

        /// <summary>
        /// Empties a subreport: the selection and the groups that used its tables are cleared, the
        /// formulas and objects that used them are deleted, the links from the main report that
        /// point at them are dropped (with the hidden parameters behind them) and the tables are
        /// removed. The subreport then prints nothing and its queries are no longer run.
        /// </summary>
        private static JObject EmptySubreport(E.ReportDocument main, string subreport)
        {
            var removed = new JArray();
            var failed = new List<string>();
            try
            {
                var ras = Ras.For(main, subreport);
                var tables = ras.Db.Database.Tables.Cast<DD.Table>().ToList();
                var allForms = tables.SelectMany(t => t.DataFields.Cast<DD.ISCRField>().Select(f => f.FormulaForm)).ToList();
                bool Uses(string s) => s != null && allForms.Any(f => s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);

                // The data definition has to be read from the SAME subreport instance the RAS
                // controllers work on. ReportIO.Scope() opens a new instance of the subreport
                // (OpenSubreport), and with it the instance held by the controllers goes stale: the
                // changes made through it are then silently dropped when the report is saved.
                var subDoc = main.Subreports.Cast<E.ReportDocument>().FirstOrDefault(s => Eq(s.Name, subreport));
                var dd = subDoc?.DataDefinition;
                if (dd != null)
                {
                    // The selection usually filters by the hidden parameter of a link, and that
                    // parameter cannot be removed while the selection uses it.
                    if (Uses(dd.RecordSelectionFormula)) dd.RecordSelectionFormula = "";
                    if (Uses(dd.GroupSelectionFormula)) dd.GroupSelectionFormula = "";
                }

                // A group or a sort on a FORMULA that uses the tables holds them too, and the form
                // of the formula does not name any field of the tables: its text does.
                var formulaForms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in ras.DataDef.DataDefinition.FormulaFields.Cast<DD.ISCRField>().OfType<DD.FormulaField>())
                    if (Uses(f.Text)) formulaForms.Add(f.FormulaForm);

                // The conditions of the sections that use the tables keep them alive too.
                foreach (var item in ras.AllConditions())
                {
                    if (!item.Value.Any(c => Uses(c.Value))) continue;
                    RD.Section sec = null;
                    try { sec = ras.Section(item.Key); } catch { }
                    if (sec == null) continue;                    // an object: handled below
                    var copy = (RD.Section)sec.Clone(true);
                    foreach (var path in item.Value.Keys.ToList())
                    {
                        if (!Uses(item.Value[path])) continue;
                        // the section is not printed anyway once the subreport is emptied
                        try { Conditions.Set(copy, typeof(RD.Section), path, "true"); } catch { }
                    }
                    try
                    {
                        ras.ReportDef.ReportSectionController.SetProperty(sec,
                            CrystalDecisions.ReportAppServer.Controllers.CrReportSectionPropertyEnum.crReportSectionPropertyFormat, copy.Format);
                    }
                    catch { }
                }

                // objects (and their conditions) that use the tables or the formulas that use them.
                // They go BEFORE the formulas: a text object that embeds a field of a table keeps
                // that table (and the formulas on it) alive, and Crystal then refuses to remove
                // the formula.
                foreach (var o in ras.Objects().ToList())
                {
                    var conditions = Conditions.Scan(o, Ras.DeclaredType(o));
                    var usesField = Uses(RdText(o)) || conditions.Values.Any(Uses);
                    var usesFormula = formulaForms.Any(f => (RdText(o) ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!usesField && !usesFormula) continue;
                    // The object is removed, not modified: Modify replaces it by the clone, and a
                    // later Remove would then remove the original and leave the clone behind.
                    try { ras.ReportDef.ReportObjectController.Remove(o); }
                    catch (Exception ex) { failed.Add("objeto " + o.Name + ": " + ex.Message.Trim()); }
                }

                // groups whose condition field belongs to one of the tables
                foreach (var g in ras.DataDef.DataDefinition.Groups.Cast<DD.Group>().ToList())
                {
                    var cf = g.ConditionField?.FormulaForm;
                    if (!Uses(cf) && !formulaForms.Contains(cf)) continue;
                    try { ras.DataDef.GroupController.Remove(g); } catch (Exception ex) { failed.Add("grupo " + g.ConditionField?.FormulaForm + ": " + ex.Message.Trim()); }
                }

                // sorts on a field of one of the tables hold them too
                foreach (var s in ras.DataDef.DataDefinition.Sorts.Cast<DD.Sort>().ToList())
                {
                    var sf = s.SortField?.FormulaForm;
                    if (!Uses(sf) && !formulaForms.Contains(sf)) continue;
                    try { ras.DataDef.SortController.Remove(s); } catch (Exception ex) { failed.Add("sort: " + ex.Message.Trim()); }
                }

                // formulas that use the tables: the objects bound to them go first, otherwise
                // Crystal refuses to remove the formula.
                foreach (var f in ras.DataDef.DataDefinition.FormulaFields.Cast<DD.ISCRField>().ToList())
                {
                    if (!Uses(f.FormulaForm) && !formulaForms.Contains(f.FormulaForm)) continue;
                    foreach (var o in ras.Objects().OfType<RD.FieldObject>().Where(x => Eq(x.DataSourceName, f.FormulaForm)).ToList())
                    {
                        try { ras.ReportDef.ReportObjectController.Remove(o); } catch (Exception ex) { failed.Add("objeto " + o.Name + ": " + ex.Message.Trim()); }
                    }
                    try { ras.DataDef.FormulaFieldController.Remove(f); } catch (Exception ex) { failed.Add("formula " + f.FormulaForm + ": " + ex.Message.Trim()); }
                }

                // the links of the main report that point at a field of these tables, and the hidden
                // parameters behind them: without this the tables cannot be dropped. Only the
                // subreport side counts: the main side may name a field of the same table of the
                // main report, and that link belongs to a live subreport.
                foreach (var t in tables)
                {
                    var tForms = t.DataFields.Cast<DD.ISCRField>().Select(f => f.FormulaForm).ToList();
                    foreach (var grp in SubreportLinksUsing(main, subreport, null).GroupBy(x => x.Subreport))
                    {
                        var drop = grp.Where(x => LinkUsesField(x.Link, tForms, true)).Select(x => x.Link).ToList();
                        if (drop.Count > 0) DropSubreportLinks(main, grp.Key, drop);
                    }
                }

                foreach (var t in tables)
                {
                    try { ras.Db.RemoveTable(t.Alias); removed.Add(t.Alias); }
                    catch (COMException ex) { failed.Add(t.Alias + ": " + ex.Message.Trim()); }
                }
            }
            catch (Exception ex) { failed.Add("subreport: " + ex.Message.Trim()); }
            return new JObject { ["removed"] = removed, ["failed"] = new JArray(failed) };
        }

        /// <summary>
        /// Drops the given links and the hidden parameters behind them ("Pm-..."). The parameter of
        /// a field link lives in the subreport's own data definition; a parameter link uses the
        /// parameter of the main report.
        /// </summary>
        private static List<string> DropSubreportLinks(E.ReportDocument main, string subreport, IEnumerable<RD.SubreportLink> drop)
        {
            var dropList = drop?.ToList() ?? new List<RD.SubreportLink>();
            var removedParams = new List<string>();
            if (dropList.Count == 0) return removedParams;

            var controller = main.ReportClientDocument.SubreportController;
            var current = controller.GetSubreportLinks(subreport).Cast<RD.SubreportLink>().ToList();
            var keep = new RD.SubreportLinks();
            foreach (var l in current)
            {
                bool hit = dropList.Any(d => Eq(d.MainReportFieldName, l.MainReportFieldName)
                                         && Eq(d.SubreportFieldName, l.SubreportFieldName));
                if (!hit)
                {
                    keep.Add(new RD.SubreportLink
                    {
                        MainReportFieldName = l.MainReportFieldName,
                        SubreportFieldName = l.SubreportFieldName,
                        LinkedParameterName = l.LinkedParameterName,
                    });
                    continue;
                }
                var p = Norm(l.LinkedParameterName, "?");
                if (!string.IsNullOrEmpty(p) && !removedParams.Contains(p)) removedParams.Add(p);
            }
            try { controller.SetSubreportLinks(subreport, keep); }
            catch (COMException) { /* the links stay; the caller will report the refusal */ }

            foreach (var p in removedParams)
            {
                // The hidden parameter of a field link lives in the subreport's own definition.
                try
                {
                    var subRas = Ras.For(main, subreport);
                    var def = subRas.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>()
                                .FirstOrDefault(x => Eq(x.Name, p));
                    if (def != null) subRas.DataDef.ParameterFieldController.Remove(def);
                }
                catch { /* not in the subreport */ }
                // A parameter link uses a parameter of the main report.
                try
                {
                    var mainRas = Ras.For(main, null);
                    var def = mainRas.DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>()
                                .FirstOrDefault(x => Eq(x.Name, p));
                    if (def != null) mainRas.DataDef.ParameterFieldController.Remove(def);
                }
                catch { /* not in the main report */ }
            }
            return removedParams;
        }

        private static string ExistingSubreport(E.ReportDocument main, string name)
        {
            var names = SubreportNames(main);
            return names.FirstOrDefault(n => Eq(n, name))
                   ?? throw new ToolError($"Subreport '{name}' not found. Subreports: {(names.Count == 0 ? "none" : string.Join(", ", names))}.");
        }

        private static JToken AddSubreport(JObject a) => Edit(a, main =>
        {
            if (Sub(a) != null) throw new ToolError("Subreports cannot contain subreports; omit subreport.");
            var ras = Ras.For(main, null);
            var section = ras.Section((string)a["section"]);
            int left = (int)a["left"], top = (int)a["top"], width = (int)a["width"], height = (int)a["height"];
            // Crystal refuses to save an object that does not fit its section ("Invalid section height").
            var engineSection = main.ReportDefinition.Sections.Cast<E.Section>().First(s => Eq(s.Name, section.Name));
            var grown = engineSection.Height < top + height;
            if (grown) engineSection.Height = top + height;

            // Insert a subreport that is already embedded in the report again: the same data
            // definition and the same links, in a new object. It is the way to replace a subreport
            // object that does not render any more.
            var reuse = ((string)a["from_subreport"] ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(reuse))
            {
                var subName = ExistingSubreport(main, reuse);
                var newObj = new RD.SubreportObject
                {
                    SubreportName = subName,
                    Left = left,
                    Top = top,
                    Width = width,
                    Height = height,
                };
                var nm = ((string)a["name"] ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(nm)) newObj.Name = nm;
                var before0 = new HashSet<string>(ras.Objects().Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
                try
                {
                    ras.ReportDef.ReportObjectController.Add(newObj, section, -1);
                }
                catch (COMException ex)
                {
                    throw new ToolError($"Crystal does not allow adding a subreport object to a report: {ex.Message.Trim()} " +
                                        "Import the subreport from a .rpt file instead (source_path), which is the only way " +
                                        "the runtime creates subreport objects.");
                }
                var added0 = ras.Objects().Select(o => o.Name).Where(n => !before0.Contains(n)).ToList();
                return new JObject
                {
                    ["subreport"] = subName,
                    ["object"] = added0.FirstOrDefault() ?? newObj.Name,
                    ["action"] = "added",
                    ["reused"] = true,
                };
            }

            var source = Path.GetFullPath(Environment.ExpandEnvironmentVariables(((string)a["source_path"] ?? "").Trim().Trim('"')));
            if (!File.Exists(source) || !source.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase)) throw new ToolError("source_path must be an existing .rpt file: " + source);
            if (Eq(source, ReportIO.ResolvePath((string)a["path"]))) throw new ToolError("A report cannot import itself; copy it first and import the copy.");
            var name = string.IsNullOrWhiteSpace((string)a["name"]) ? Path.GetFileName(source) : ((string)a["name"]).Trim();
            if (SubreportNames(main).Any(n => Eq(n, name))) throw new ToolError($"There is already a subreport named '{name}'. Pass another name.");

            var before = new HashSet<string>(ras.Objects().Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
            try { main.ReportClientDocument.SubreportController.ImportSubreportEx(name, source, section, left, top, width, height); }
            catch (COMException ex) { throw new ToolError($"Crystal could not import {source}: {ex.Message.Trim()}"); }
            var obj = ras.Objects().Select(o => o.Name).FirstOrDefault(n => !before.Contains(n));

            var res = new JObject
            {
                ["subreport"] = name, ["object"] = obj, ["section"] = section.Name, ["action"] = "added",
                ["subreport_parameters"] = new JArray(Ras.For(main, name).DataDef.DataDefinition.ParameterFields.Cast<DD.ISCRField>().Select(p => p.FormulaForm)),
            };
            if (grown) res["section_height"] = top + height;
            if (a["links"] is JArray links && links.Count > 0) res["links"] = ApplyLinks(main, name, links, false);
            else if (((JArray)res["subreport_parameters"]).Count > 0)
                res["note"] = "The subreport's parameters will be prompted for unless linked: use set_subreport_links (e.g. {?Start} -> {?Start}).";
            return res;
        });

        private static JToken SetSubreportLinks(JObject a) => Edit(a, main =>
        {
            var name = ExistingSubreport(main, (string)a["subreport"]);
            if (!(a["links"] is JArray links)) throw new ToolError("links must be an array of {\"main\": ..., \"sub\": ...} ([] removes every link).");
            return new JObject { ["subreport"] = name, ["links"] = ApplyLinks(main, name, links, (bool?)a["replace"] ?? false) };
        });

        private static bool SamePair(string a1, string a2, string b1, string b2) =>
            (Eq(a1, b1) && Eq(a2, b2)) || (Eq(a1, b2) && Eq(a2, b1));

        private static JArray LinkListOf(DD.Database db) =>
            new JArray(db.TableLinks.Cast<DD.TableLink>()
                .Select(l => $"{l.SourceTableAlias} {l.JoinType} {l.TargetTableAlias}"));

        /// <summary>
        /// Changes the join type of a table link. An inner join drops the records of the main table
        /// that have no matching row in the joined one, so a report can come out empty even though
        /// the data is there; a left outer join keeps them.
        /// </summary>
        private static JToken SetTableLink(JObject a) => Edit(a, main =>
        {
            var ras = Ras.For(main, Sub(a));
            var source = (string)a["source"];
            var target = (string)a["target"];
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
                throw new ToolError("Give source and target as 'Table.Field'.");

            var srcFields = source.Split(',').Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
            var dstFields = target.Split(',').Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
            if (srcFields.Count != dstFields.Count)
                throw new ToolError("source and target must have the same number of fields.");
            if (!srcFields[0].Contains(".") || !dstFields[0].Contains("."))
                throw new ToolError("source and target must be 'Table.Field'.");
            var srcTable = srcFields[0].Split('.')[0];
            var dstTable = dstFields[0].Split('.')[0];

            var join = ((string)a["join"] ?? "").Trim().ToLowerInvariant();
            bool remove = join == "none" || join == "remove";
            var joinType = remove ? DD.CrTableJoinOperatorEnum.crTableJoinOperatorInnerJoin : join switch
            {
                "inner" or "equal" => DD.CrTableJoinOperatorEnum.crTableJoinOperatorInnerJoin,
                "left" or "leftouter" or "left_outer" => DD.CrTableJoinOperatorEnum.crTableJoinOperatorLeftOuterJoin,
                "right" or "rightouter" or "right_outer" => DD.CrTableJoinOperatorEnum.crTableJoinOperatorRightOuterJoin,
                "outer" or "full" => DD.CrTableJoinOperatorEnum.crTableJoinOperatorFullOuterJoin,
                _ => throw new ToolError("join must be 'inner', 'left' or 'none'."),
            };

            // The link between two tables has to be changed through the controller: rebuilding the
            // TableLinks collection is discarded when the report is saved, because the designer
            // keeps the link in the tables themselves.
            var db = ras.Db.Database;
            var existing = db.TableLinks.Cast<DD.TableLink>()
                .Where(l => SamePair(l.SourceTableAlias, l.TargetTableAlias, srcTable, dstTable)).ToList();
            foreach (var l in existing) ras.Db.RemoveTableLink(l);

            // The join (operator and fields) lives in its own collection; the designer derives the
            // links from it, so it has to be updated as well.
            var joins = db.TableJoins;
            var currentIdx = -1;
            for (int i = 0; i < joins.Count; i++)
            {
                var j = (DD.TableJoin)joins[i];
                if (Eq(j.SourceTableAlias, srcTable) && Eq(j.TargetTableAlias, dstTable)) { currentIdx = i; break; }
            }
            if (currentIdx >= 0) joins.Remove(currentIdx);

            if (!remove)
            {
                var j = new DD.TableJoin
                {
                    SourceTableAlias = srcTable,
                    TargetTableAlias = dstTable,
                    JoinOperator = joinType,
                    EnforceJoin = DD.CrTableJoinEnforcedEnum.crTableJoinEnforcedBoth,
                };
                var fl = new DD.FieldLinks();
                for (int i = 0; i < srcFields.Count; i++)
                    fl.Add(new DD.FieldLink
                    {
                        FromField = Field(db, srcTable, srcFields[i]),
                        ToField = Field(db, dstTable, dstFields[i]),
                        LinkOperator = DD.CrFieldLinkOperatorEnum.crFieldLinkOperatorEqualLink,
                    });
                j.FieldLinks = fl;
                joins.Add(j);

                // The link itself: the field names are stored without the table prefix; with it
                // Crystal builds the link as "ALIAS.ALIAS.FIELD".
                var link = new DD.TableLink
                {
                    SourceTableAlias = srcTable,
                    TargetTableAlias = dstTable,
                    SourceFieldNames = Strings(srcFields.Select(Bare).ToList()),
                    TargetFieldNames = Strings(dstFields.Select(Bare).ToList()),
                    JoinType = joinType == DD.CrTableJoinOperatorEnum.crTableJoinOperatorLeftOuterJoin
                        ? DD.CrTableJoinTypeEnum.crTableJoinTypeLeftOuterJoin
                        : DD.CrTableJoinTypeEnum.crTableJoinTypeEqualJoin,
                };
                ras.Db.AddTableLink(link);
            }

            // A table that can be reached by two different paths (e.g. CRD1 through ODLN and also
            // through OCRD) cannot be joined with an outer join: Crystal builds an invalid query and
            // the report fails with "Error de conector de base de datos". The redundant path is
            // reported, and dropped when the caller asks for it (drop_conflicts).
            var dropped = new JArray();
            var conflicts = new JArray();
            if (!remove && joinType == DD.CrTableJoinOperatorEnum.crTableJoinOperatorLeftOuterJoin)
            {
                var others = db.TableLinks.Cast<DD.TableLink>()
                    .Where(l => !SamePair(l.SourceTableAlias, l.TargetTableAlias, srcTable, dstTable)).ToList();
                // tables that can be reached from the source without going through the target
                var reach = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { srcTable };
                bool grown = true;
                while (grown)
                {
                    grown = false;
                    foreach (var l in others)
                    {
                        if (Eq(l.SourceTableAlias, dstTable) || Eq(l.TargetTableAlias, dstTable)) continue;
                        if (reach.Contains(l.SourceTableAlias) && reach.Add(l.TargetTableAlias)) grown = true;
                        if (reach.Contains(l.TargetTableAlias) && reach.Add(l.SourceTableAlias)) grown = true;
                    }
                }
                var conflicting = others.Where(l =>
                    Eq(l.TargetTableAlias, dstTable) ? reach.Contains(l.SourceTableAlias)
                    : Eq(l.SourceTableAlias, dstTable) && reach.Contains(l.TargetTableAlias)).ToList();
                foreach (var l in conflicting)
                    conflicts.Add($"{l.SourceTableAlias} -> {l.TargetTableAlias}");

                bool drop = (bool?)a["drop_conflicts"] ?? false;
                if (drop)
                {
                    foreach (var l in conflicting)
                    {
                        dropped.Add($"{l.SourceTableAlias} -> {l.TargetTableAlias}");
                        ras.Db.RemoveTableLink(l);
                    }
                    if (conflicting.Count > 0)
                    {
                        // the join of the dropped path has to go as well
                        for (int i = joins.Count - 1; i >= 0; i--)
                        {
                            var j = (DD.TableJoin)joins[i];
                            if ((Eq(j.SourceTableAlias, dstTable) || Eq(j.TargetTableAlias, dstTable))
                                && !Eq(j.SourceTableAlias, srcTable) && !Eq(j.TargetTableAlias, srcTable))
                                joins.Remove(i);
                        }
                    }
                }
            }

            return Compact(new JObject
            {
                ["source"] = source,
                ["target"] = target,
                ["join"] = remove ? "none" : join,
                ["removed"] = remove,
                ["conflicting_links"] = conflicts,
                ["dropped_links"] = dropped,
                ["links"] = LinkListOf(db),
                ["table_joins"] = new JArray(db.TableJoins.Cast<DD.TableJoin>().Select(j =>
                    new JObject { ["source"] = j.SourceTableAlias, ["target"] = j.TargetTableAlias, ["operator"] = j.JoinOperator.ToString() })),
            });
        });

        /// <summary>Builds a RAS Strings collection out of the given names.</summary>
        private static DD.Strings Strings(List<string> names)
        {
            var s = new DD.StringsClass();
            foreach (var n in names) s.Add(n);
            return s;
        }

        /// <summary>The field name without the "Table." prefix.</summary>
        private static string Bare(string name) => name.Contains(".") ? name.Split('.').Last() : name;

        /// <summary>Finds a field of a table by name (e.g. "DocEntry"), for building a join.</summary>
        private static DD.ISCRField Field(DD.Database db, string alias, string name)
        {
            // the caller passes "Table.Field"; here only the field name is needed
            var field = name.Contains(".") ? name.Split('.').Last() : name;
            var table = db.Tables.Cast<DD.Table>().FirstOrDefault(t => Eq(t.Alias, alias))
                        ?? throw new ToolError($"No table with alias '{alias}'.");
            var f = table.DataFields.Cast<DD.ISCRField>().FirstOrDefault(x => Eq(x.Name, field))
                    ?? throw new ToolError($"Table '{alias}' has no field '{field}'.");
            return f;
        }

        private static bool SameFields(object names, List<string> wanted)
        {
            var list = (names as object[] ?? new object[0]).Select(o => Convert.ToString(o)).ToList();
            return list.Count == wanted.Count && !wanted.Where((w, i) => !Eq(list[i], w)).Any();
        }

        /// <summary>
        /// Adds (or with replace, sets) links. A link passes a main report value to the subreport:
        /// a main parameter to a subreport parameter ({?Start} -> {?Start}), or a main field/formula to a subreport field
        /// ({Orders.Customer} -> {Lines.Customer}). For a field link Crystal creates the parameter {?Pm-Orders.Customer}
        /// but, unlike the designer, does not filter the subreport by it, so the record selection is extended here.
        /// </summary>
        private static JArray ApplyLinks(E.ReportDocument main, string name, JArray requested, bool replace)
        {
            var controller = main.ReportClientDocument.SubreportController;
            var mainRas = Ras.For(main, null);
            var subRas = Ras.For(main, name);
            var subDoc = main.OpenSubreport(name);

            // SetSubreportLinks replaces every link, so start from the current ones.
            var current = controller.GetSubreportLinks(name).Cast<RD.SubreportLink>()
                .Select(l => (Main: l.MainReportFieldName, Sub: l.SubreportFieldName, Param: l.LinkedParameterName)).ToList();
            var removed = replace ? current.ToList() : new List<(string Main, string Sub, string Param)>();
            if (replace) current.Clear();
            var filters = new List<(string Field, string Param)>();
            var requestedFieldLinks = new List<(string Main, string Field)>();

            foreach (var item in requested)
            {
                if (!(item is JObject o) || string.IsNullOrWhiteSpace((string)o["main"]))
                    throw new ToolError("Each link is {\"main\": \"{?Param} or {Table.Field}\", \"sub\": \"{?Param} or {Table.Field}\"}.");
                var mainField = mainRas.Field((string)o["main"]);
                var mainForm = mainField.FormulaForm;
                // Default: the subreport field or parameter with the same name.
                var subField = subRas.Field(string.IsNullOrWhiteSpace((string)o["sub"]) ? mainForm : (string)o["sub"]);
                bool subIsParam = subField.Kind == DD.CrFieldKindEnum.crFieldKindParameterField;
                if (subIsParam && !SameType(mainField.Type, subField.Type))
                    throw new ToolError($"{mainForm} is {TypeText(mainField.Type)} but the subreport's {subField.FormulaForm} is {TypeText(subField.Type)}.");

                // Crystal's own naming for the parameter behind a field link. A link to a parameter
                // passes the value straight to it, so the parameter is the linked name itself; a link
                // to a field goes through a hidden parameter ("Pm-<field>") that Crystal creates.
                var param = subIsParam ? subField.FormulaForm : "{?Pm-" + Norm(mainForm, null) + "}";
                if (!subIsParam)
                {
                    filters.Add((subField.FormulaForm, param));
                    requestedFieldLinks.Add((mainForm, subField.FormulaForm));
                }
                current.RemoveAll(l => Eq(l.Sub, subField.FormulaForm));
                current.Add((mainForm, subField.FormulaForm, param));
            }

            var links = new RD.SubreportLinks();
            foreach (var l in current)
                links.Add(new RD.SubreportLink { MainReportFieldName = l.Main, SubreportFieldName = l.Sub, LinkedParameterName = l.Param });
            try { controller.SetSubreportLinks(name, links); }
            catch (COMException ex) { throw new ToolError($"Crystal refused the links: {ex.Message.Trim()}"); }

            // Crystal may rename the parameter behind a field link when the name is already taken
            // ("Pm-Orders.Customer??01"). The filter must use the name Crystal really used, or the
            // subreport reads a parameter that is never filled and returns no data.
            var actual = controller.GetSubreportLinks(name).Cast<RD.SubreportLink>()
                .Select(l => (Main: l.MainReportFieldName, Sub: l.SubreportFieldName, Param: l.LinkedParameterName)).ToList();
            for (int i = 0; i < filters.Count; i++)
            {
                var want = requestedFieldLinks[i];
                var a = actual.FirstOrDefault(x => Eq(x.Main, want.Main) && Eq(x.Sub, want.Field));
                if (!string.IsNullOrEmpty(a.Param) && !Eq(a.Param, filters[i].Param))
                    filters[i] = (filters[i].Field, a.Param);
            }

            // Filter the subreport by each new field link; drop the filters of field links that were removed.
            var dd = subDoc.DataDefinition;
            var selection = dd.RecordSelectionFormula ?? "";
            foreach (var r in removed.Where(r => !current.Any(c => Eq(c.Param, r.Param)) && !Eq(r.Sub, r.Param)
                                              && !string.IsNullOrEmpty(r.Param)))
                selection = WithoutClause(selection, $"{r.Sub} = {r.Param}");
            foreach (var (field, param) in filters)
            {
                var clause = $"{field} = {param}";
                if (selection.IndexOf(clause, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                selection = string.IsNullOrWhiteSpace(selection) ? clause : $"({selection}) and {clause}";
            }
            if (selection != (dd.RecordSelectionFormula ?? "")) dd.RecordSelectionFormula = selection;

            return LinkList(main, name);
        }

        /// <summary>
        /// Whether a main report field can feed a subreport parameter of another type. The numeric
        /// kinds are interchangeable (an int32 column can feed a "number" parameter), the rest are not.
        /// </summary>
        private static bool SameType(DD.CrFieldValueTypeEnum main, DD.CrFieldValueTypeEnum sub)
        {
            if (main == sub) return true;
            bool Numeric(DD.CrFieldValueTypeEnum t) =>
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeNumberField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeDecimalField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeCurrencyField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt16sField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt32sField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt64sField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt16uField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt32uField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt64uField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt8sField ||
                t == DD.CrFieldValueTypeEnum.crFieldValueTypeInt8uField;
            return Numeric(main) && Numeric(sub);
        }

        private static string WithoutClause(string selection, string clause)
        {
            if (Eq(selection.Trim(), clause)) return "";
            var suffix = ") and " + clause;
            var s = selection.Trim();
            return s.StartsWith("(") && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? s.Substring(1, s.Length - 1 - suffix.Length) : selection;
        }

        internal static JArray LinkList(E.ReportDocument main, string name) =>
            new JArray(main.ReportClientDocument.SubreportController.GetSubreportLinks(name).Cast<RD.SubreportLink>()
                .Select(l => string.IsNullOrEmpty(l.LinkedParameterName) || Eq(l.SubreportFieldName, l.LinkedParameterName)
                    ? $"{l.MainReportFieldName} -> {l.SubreportFieldName}"
                    : $"{l.MainReportFieldName} -> {l.SubreportFieldName} (via {l.LinkedParameterName})"));
    }
}
