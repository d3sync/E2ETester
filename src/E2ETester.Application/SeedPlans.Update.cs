using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public static partial class SeedPlans
{
    public sealed record UpdateShape(string Table,string Column,string Parameter,string[] Changed);
    public static bool IsSqlUpdate(SeedStep step) => step.Op=="sql" && step.Sql.TrimStart().StartsWith("UPDATE",StringComparison.OrdinalIgnoreCase);

    // Keep the entire target predicate visible to the locking read. Only a source join can narrow it.
    public static UpdateShape SqlUpdate(SeedStep step,DatabaseProvider? provider)
    {
        const string join = @"(?:INNER\s+)?JOIN\s+"+Table+@"\s+(?:AS\s+)?s\s+ON\s+t\."+Name+@"\s*=\s*s\."+Name;
        const string target = @"(?<table>"+Table+@")\s+(?:AS\s+)?t";
        const string assignment = @"(?:t\.)?(?<column>"+Name+@")\s*=\s*(?:@"+Name+@"|s\."+Name+")";
        const string set = @"SET\s+"+assignment+@"(?:\s*,\s*"+assignment+@")*";
        const string predicate = @"(?<key>"+Name+@")\s*=\s*@(?<param>"+Name+@")";
        const string end = @"\s*;?\s*\z";
        var options=RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var forms=new[]
        {
            target+@"\s+"+join+@"\s+"+set+@"\s+WHERE\s+t\.",
            @"t\s+"+set+@"\s+FROM\s+"+target+@"\s+"+join+@"\s+WHERE\s+t\.",
            target+@"\s+"+set+@"\s+FROM\s+"+Table+@"\s+(?:AS\s+)?s\s+WHERE\s+t\."+Name+@"\s*=\s*s\."+Name+@"\s+AND\s+t\.",
            @"(?<table>"+Table+@")\s+"+set+@"\s+WHERE\s+"
        };
        var dialect=provider switch { DatabaseProvider.MySql=>0, DatabaseProvider.SqlServer=>1, _=>2 };
        var match=new[]{forms[dialect],forms[3]}.Select(form=>Regex.Match(step.Sql,@"\A\s*UPDATE\s+"+form+predicate+end,options,TimeSpan.FromSeconds(1)))
            .FirstOrDefault(m=>m.Success) ?? throw new InvalidDataException("SQL updates need an exact parameterized target key. Use t and s for joined tables.");
        var table=match.Groups["table"].Value;
        var key=match.Groups["key"].Value;
        var parameter=match.Groups["param"].Value;
        var columns=match.Groups["column"].Captures.Select(c=>c.Value).ToArray();
        const string original=@"(?<column>"+Name+@")\s*=\s*@(?<value>"+Name+")";
        var cleanup=step.Cleanup!;
        var undo=Regex.Match(cleanup.Sql,@"\A\s*UPDATE\s+(?<table>"+Table+@")\s+SET\s+"+original+
            @"(?:\s*,\s*"+original+@")*\s+WHERE\s+"+predicate+end,options,TimeSpan.FromSeconds(1));
        var input=step.Parameters.SingleOrDefault(p=>p.Name.TrimStart('@')==parameter);
        if (provider==DatabaseProvider.PostgreSql && columns.Append(table).Append(key).Any(n=>n!=n.ToLowerInvariant()))
            throw new InvalidDataException("Use lower-case PostgreSQL target identifiers in raw SQL.");
        if (cleanup.Parameters.Any(p=>p.Name.TrimStart('@').StartsWith("original_",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Cleanup parameters beginning with original_ are reserved for captured values.");
        if (!undo.Success || undo.Groups["table"].Value!=table || undo.Groups["key"].Value!=key ||
            undo.Groups["param"].Value!=parameter || input==null || input.IsNull ||
            cleanup.Parameters.SingleOrDefault(p=>p.Name.TrimStart('@')==parameter)!=input ||
            columns.Contains(key,StringComparer.OrdinalIgnoreCase) || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Length ||
            !columns.Order().SequenceEqual(undo.Groups["column"].Captures.Select(c=>c.Value).Order()) ||
            cleanup.ExpectAffected!=step.ExpectAffected)
            throw new InvalidDataException("SQL cleanup must update the same columns by the same key and affected count.");
        for (int i=0;i<columns.Length;i++)
        {
            var name=undo.Groups["value"].Captures[i].Value;
            if (name!="original_"+undo.Groups["column"].Captures[i].Value && !cleanup.Parameters.Any(p=>p.Name.TrimStart('@')==name))
                throw new InvalidDataException("Bind each cleanup value or use @original_column.");
        }
        return new(table,key,parameter,columns);
    }
}
