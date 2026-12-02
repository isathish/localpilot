using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LocalPilot.Acp.Sql;

/// <summary>
/// A summary of a showplan XML document (an estimated or actual execution plan, as SSMS's "Show Execution Plan XML…",
/// a saved .sqlplan file or SET SHOWPLAN_XML give it) small enough for a prompt: per statement its cost, the costliest
/// operators, warnings, missing indexes, and estimated against actual rows (pure, unit-tested).
/// </summary>
public static class ShowPlan
{
    public const string Namespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly XNamespace Ns = Namespace;

    /// <summary>Whether a text is a showplan XML document (by its root element).</summary>
    public static bool IsPlanXml(string? text)
    {
        string t = (text ?? string.Empty).TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (!t.StartsWith("<", StringComparison.Ordinal))
        {
            return false;
        }

        int root = t.IndexOf("<ShowPlanXML", StringComparison.Ordinal);
        return root >= 0 && root < 512;
    }

    /// <summary>The summary, at most <paramref name="maxChars"/> long; throws <see cref="FormatException"/> if the XML is not a plan.</summary>
    public static string Summarize(string xml, int maxChars = 12_000, int topOperators = 8)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml.TrimStart('﻿'));
        }
        catch (XmlException e)
        {
            throw new FormatException("The execution plan is not valid XML: " + e.Message, e);
        }

        if (doc.Root?.Name != Ns + "ShowPlanXML")
        {
            throw new FormatException("The document is not a SQL Server execution plan (ShowPlanXML).");
        }

        bool actual = doc.Descendants(Ns + "RunTimeInformation").Any();
        var sb = new StringBuilder();
        sb.Append(actual ? "Actual" : "Estimated").Append(" execution plan");
        string? build = Attr(doc.Root, "Build");
        sb.Append(build is null ? string.Empty : $" (SQL Server build {build})").Append(".\n");

        int n = 0;
        foreach (var stmt in doc.Descendants(Ns + "StmtSimple"))
        {
            var plan = stmt.Element(Ns + "QueryPlan");
            n++;
            sb.Append('\n').Append("Statement ").Append(n);
            double cost = Num(stmt, "StatementSubTreeCost");
            sb.Append(": cost ").Append(Fmt(cost));
            if (Attr(stmt, "StatementEstRows") is not null)
            {
                sb.Append(", estimated rows ").Append(Fmt(Num(stmt, "StatementEstRows")));
            }

            if (Attr(stmt, "StatementOptmEarlyAbortReason") is string abort)
            {
                sb.Append(", optimizer stopped early: ").Append(abort);
            }

            sb.Append('\n');
            if (Attr(stmt, "StatementText") is string text)
            {
                sb.Append("  ").Append(Shorten(OneLine(text), 300)).Append('\n');
            }

            if (plan is null)
            {
                continue;
            }

            if (Attr(plan, "DegreeOfParallelism") is string dop && dop != "0" && dop != "1")
            {
                sb.Append("  Parallel plan, DOP ").Append(dop).Append('\n');
            }

            if (Attr(plan, "NonParallelPlanReason") is string why)
            {
                sb.Append("  Not parallel: ").Append(why).Append('\n');
            }

            if (plan.Element(Ns + "MemoryGrantInfo") is XElement grant && Attr(grant, "SerialDesiredMemory") is not null)
            {
                sb.Append("  Memory grant: desired ").Append(Attr(grant, "SerialDesiredMemory")).Append(" KB");
                sb.Append(Attr(grant, "GrantedMemory") is string g ? $", granted {g} KB" : string.Empty);
                sb.Append(Attr(grant, "MaxUsedMemory") is string used ? $", used {used} KB" : string.Empty).Append('\n');
            }

            foreach (var w in Warnings(plan.Element(Ns + "Warnings")))
            {
                sb.Append("  Warning: ").Append(w).Append('\n');
            }

            foreach (var m in MissingIndexes(plan))
            {
                sb.Append("  Missing index: ").Append(m).Append('\n');
            }

            var ops = plan.Descendants(Ns + "RelOp").Select(op => Operator(op, cost)).ToList();
            sb.Append("  Operators: ").Append(ops.Count).Append('\n');
            var costliest = ops.OrderByDescending(o => o.OwnCost).Take(topOperators).ToList();
            foreach (var op in costliest.Concat(ops.Where(o => !costliest.Contains(o) && o.Notes.Count > 0).Take(topOperators)))
            {
                sb.Append("  - ").Append(op.Describe()).Append('\n');
            }

            if (sb.Length > maxChars)
            {
                break;
            }
        }

        if (n == 0)
        {
            sb.Append("The plan has no statements.\n");
        }

        string result = sb.ToString();
        return result.Length <= maxChars ? result : result.Substring(0, maxChars) + "\n(The plan summary was cut.)\n";
    }

    private static PlanOperator Operator(XElement op, double statementCost)
    {
        double subtree = Num(op, "EstimatedTotalSubtreeCost");
        double children = Children(op).Sum(c => Num(c, "EstimatedTotalSubtreeCost"));
        double own = Math.Max(0, subtree - children);
        string physical = Attr(op, "PhysicalOp") ?? "?";
        string logical = Attr(op, "LogicalOp") ?? physical;
        double estRows = Num(op, "EstimateRows");
        double? executions = Attr(op, "EstimateRebinds") is null ? null : 1 + Num(op, "EstimateRebinds") + Num(op, "EstimateRewinds");

        // The operator's own object (an index or table), not one of a child's.
        var obj = OwnElements(op, Ns + "Object").FirstOrDefault();
        string? target = obj is null ? null : string.Join(".", new[] { Attr(obj, "Schema"), Attr(obj, "Table"), Attr(obj, "Index") }.Where(s => !string.IsNullOrEmpty(s)));

        long? actualRows = null;
        if (op.Element(Ns + "RunTimeInformation") is XElement rt)
        {
            actualRows = rt.Elements(Ns + "RunTimeCountersPerThread").Sum(c => (long)Num(c, "ActualRows"));
        }

        var notes = new List<string>();
        if (physical is "Key Lookup" or "RID Lookup")
        {
            notes.Add("lookup: a covering index could remove it");
        }

        if ((physical is "Table Scan" or "Clustered Index Scan" or "Index Scan") && Math.Max(estRows, actualRows ?? 0) >= 10_000)
        {
            notes.Add("large scan");
        }

        if (physical == "Sort" || logical.Contains("Spool"))
        {
            notes.Add(physical == "Sort" ? "sort" : "spool");
        }

        if (actualRows is long a && Math.Max(a, estRows) >= 100 && (a > estRows * 10 || estRows > Math.Max(1, a) * 10))
        {
            notes.Add($"estimate off: estimated {Fmt(estRows)} rows, actual {a.ToString("N0", CultureInfo.InvariantCulture)}");
        }

        foreach (var w in Warnings(op.Element(Ns + "Warnings")))
        {
            notes.Add(w);
        }

        double share = statementCost > 0 ? own / statementCost * 100 : 0;
        return new PlanOperator(Attr(op, "NodeId") ?? "?", physical, logical, target, own, share, estRows, actualRows, executions, notes);
    }

    // The RelOps directly under this one (not under one of its children).
    private static IEnumerable<XElement> Children(XElement op) => OwnElements(op, Ns + "RelOp");

    private static IEnumerable<XElement> OwnElements(XElement op, XName name)
    {
        foreach (var child in op.Elements())
        {
            foreach (var e in Walk(child, name))
            {
                yield return e;
            }
        }
    }

    private static IEnumerable<XElement> Walk(XElement e, XName name)
    {
        if (e.Name == name)
        {
            yield return e;
            yield break;
        }

        if (e.Name == Ns + "RelOp")
        {
            yield break;
        }

        foreach (var child in e.Elements())
        {
            foreach (var x in Walk(child, name))
            {
                yield return x;
            }
        }
    }

    private static IEnumerable<string> Warnings(XElement? warnings)
    {
        if (warnings is null)
        {
            yield break;
        }

        foreach (var a in warnings.Attributes().Where(a => a.Value == "true" || a.Value == "1"))
        {
            yield return a.Name.LocalName;
        }

        foreach (var w in warnings.Elements())
        {
            string name = w.Name.LocalName;
            string detail = name switch
            {
                "PlanAffectingConvert" => $"{Attr(w, "ConvertIssue")}: {Attr(w, "Expression")}",
                "ColumnsWithNoStatistics" => string.Join(", ", w.Descendants(Ns + "ColumnReference").Select(Column)),
                "SpillToTempDb" => $"spill level {Attr(w, "SpillLevel")}",
                "MemoryGrantWarning" => $"{Attr(w, "GrantWarningKind")} (requested {Attr(w, "RequestedMemory")} KB, granted {Attr(w, "GrantedMemory")} KB, used {Attr(w, "MaxUsedMemory")} KB)",
                "Wait" => $"{Attr(w, "WaitType")} {Attr(w, "WaitTime")} ms",
                _ => string.Join(", ", w.Attributes().Select(a => $"{a.Name.LocalName}={a.Value}")),
            };
            yield return detail.Trim().Length > 0 && detail.Trim() != ":" ? $"{name} ({detail.Trim()})" : name;
        }
    }

    private static IEnumerable<string> MissingIndexes(XElement plan)
    {
        foreach (var group in plan.Descendants(Ns + "MissingIndexGroup"))
        {
            string impact = Fmt(Num(group, "Impact"));
            foreach (var mi in group.Elements(Ns + "MissingIndex"))
            {
                string table = string.Join(".", new[] { Attr(mi, "Database"), Attr(mi, "Schema"), Attr(mi, "Table") }.Where(s => !string.IsNullOrEmpty(s)));
                var cols = mi.Elements(Ns + "ColumnGroup").ToDictionary(
                    g => Attr(g, "Usage") ?? string.Empty,
                    g => string.Join(", ", g.Elements(Ns + "Column").Select(c => Attr(c, "Name") ?? string.Empty)));
                string Part(string usage) => cols.TryGetValue(usage, out var v) ? v : string.Empty;
                var keys = new[] { Part("EQUALITY"), Part("INEQUALITY") }.Where(s => s.Length > 0);
                string include = Part("INCLUDE");
                yield return $"{table} ({string.Join(", ", keys)}){(include.Length > 0 ? $" INCLUDE ({include})" : string.Empty)}, estimated impact {impact}%";
            }
        }
    }

    private static string Column(XElement c) => string.Join(".", new[] { Attr(c, "Table"), Attr(c, "Column") }.Where(s => !string.IsNullOrEmpty(s)));

    private static string? Attr(XElement? e, string name) => e?.Attribute(name)?.Value;

    private static double Num(XElement? e, string name) =>
        double.TryParse(Attr(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private static string Fmt(double v) => v >= 1000 ? v.ToString("N0", CultureInfo.InvariantCulture) : v.ToString("0.####", CultureInfo.InvariantCulture);

    private static string OneLine(string s) => string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Shorten(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    private sealed record PlanOperator(string NodeId, string Physical, string Logical, string? Target, double OwnCost, double Share, double EstRows, long? ActualRows, double? Executions, IReadOnlyList<string> Notes)
    {
        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append('[').Append(this.NodeId).Append("] ").Append(this.Physical);
            if (this.Logical != this.Physical)
            {
                sb.Append(" (").Append(this.Logical).Append(')');
            }

            if (this.Target is { Length: > 0 })
            {
                sb.Append(" on ").Append(this.Target);
            }

            sb.Append(": ").Append(this.Share.ToString("0.#", CultureInfo.InvariantCulture)).Append("% of cost, est. rows ").Append(Fmt(this.EstRows));
            if (this.ActualRows is long a)
            {
                sb.Append(", actual rows ").Append(a.ToString("N0", CultureInfo.InvariantCulture));
            }

            if (this.Executions is double e && e > 1)
            {
                sb.Append(", est. executions ").Append(Fmt(e));
            }

            if (this.Notes.Count > 0)
            {
                sb.Append(" — ").Append(string.Join("; ", this.Notes));
            }

            return sb.ToString();
        }
    }
}
