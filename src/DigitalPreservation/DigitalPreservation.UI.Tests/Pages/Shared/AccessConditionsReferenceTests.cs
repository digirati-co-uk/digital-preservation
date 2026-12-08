using System.Text.Json;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.AccessConditions;
using DigitalPreservation.UI.Pages;
using DigitalPreservation.UI.Pages.Shared;
using FluentAssertions;

namespace DigitalPreservation.UI.Tests.Pages.Shared;

/// <summary>
/// The access conditions reference page (issue #536) lays the profile out for people; it must say
/// what the profile says. These run against the Leeds profile as deployed.
/// </summary>
public class AccessConditionsReferenceTests
{
    private const string Tier = "tier";

    private static AccessConditionProfile Leeds() =>
        AccessConditionProfile.FromJson(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AccessConditionProfiles", "leeds.json")));

    private static AccessConditionsReference Reference() => AccessConditionsReference.From(Leeds());

    [Fact]
    public void Every_Outcome_Is_The_Profiles_Own_Answer()
    {
        var profile = Leeds();
        var reference = AccessConditionsReference.From(profile);

        foreach (var restriction in profile.RestrictionAxis.Values)
        {
            foreach (var statement in profile.Statements!.Values)
            {
                reference.Outcome(restriction.Value, statement.Value).Should().Equal(
                    profile.Statements.ResolveDerived([restriction.Value], statement.Value),
                    $"{restriction.Value} with {statement.Value}");
            }
        }
    }

    [Fact]
    public void Nothing_Set_At_All_Derives_Nothing_As_In_The_Mets_Writer()
    {
        var reference = Reference();

        reference.Outcome(null, null).Should().BeEmpty();
        // One of the two is enough for the matrix's "nothing set" row or column to apply.
        reference.Outcome(null, "out-of-copyright").Should().ContainKey(Tier);
        reference.Outcome("PA1", null).Should().ContainKey(Tier);
    }

    [Fact]
    public void Matrix_Has_A_Row_Per_Level_And_A_Column_Per_Category_Plus_The_Fallbacks()
    {
        var profile = Leeds();
        var matrix = Reference().Matrices.Should().ContainSingle().Subject;

        matrix.Rows.Where(r => !r.Fallback).Select(r => r.Key)
            .Should().Equal(profile.RestrictionAxis.Values.Select(v => v.Value));
        matrix.Columns.Where(c => !c.Fallback).Select(c => c.Key)
            .Should().Equal(profile.Statements!.Categories.Select(c => c.Value));
        matrix.Rows.Where(r => r.Fallback).Select(r => r.Key)
            .Should().Equal(StatementProfile.NoneKey, StatementProfile.Wildcard);
        matrix.Columns.Where(c => c.Fallback).Select(c => c.Key)
            .Should().Equal(StatementProfile.NoneKey, StatementProfile.Wildcard);
    }

    [Fact]
    public void Matrix_Cells_Are_Looked_Up_From_The_Profile()
    {
        var profile = Leeds();
        var derived = profile.Statements!.Derived.Single();
        var matrix = Reference().Matrices.Single();

        foreach (var row in matrix.Rows.Where(r => !r.Fallback))
        {
            for (var i = 0; i < matrix.Columns.Count; i++)
            {
                var column = matrix.Columns[i];
                row.Cells[i].Value.Should().Be(derived.Lookup(row.Key, column.Key), $"{row.Key} / {column.Key}");
            }
        }
    }

    [Fact]
    public void Matrix_Cell_For_Nothing_Set_At_All_Is_Empty()
    {
        var matrix = Reference().Matrices.Single();
        var noneRow = matrix.Rows.Single(r => r.Key == StatementProfile.NoneKey);
        var noneColumn = matrix.Columns.ToList().FindIndex(c => c.Key == StatementProfile.NoneKey);

        noneRow.Cells[noneColumn].Value.Should().BeNull();
        noneRow.Cells[noneColumn].Step.Should().Be(-1);
        // With a statement but no level, the matrix's own "nothing set" row applies.
        noneRow.Cells[0].Value.Should().NotBeNull();
    }

    [Fact]
    public void A_Cells_Step_Is_Its_Values_Position_Among_The_Derived_Values()
    {
        var reference = Reference();
        var row = reference.StatementRows.Single(r => r.Statement.Value == "inc-low-risk");
        var atPa4 = row.ByRestriction.Single(o => o.Restriction.Value == "PA4").Cells.Single();

        atPa4.Value.Should().Be("4");
        atPa4.Label.Should().Be("Tier 4 - Closed");
        atPa4.Step.Should().Be(4);
        atPa4.Steps.Should().Be(6);
    }

    [Fact]
    public void Statement_Rows_Carry_Category_Rights_And_Public_Text()
    {
        var reference = Reference();
        reference.StatementRows.Should().HaveCount(Leeds().Statements!.Values.Count);

        var orphan = reference.StatementRows.Single(r => r.Statement.Value == "inc-low-risk-orphan-2039");
        orphan.Category!.Value.Should().Be("low-risk");
        orphan.Rights.Should().Be(new Uri("http://rightsstatements.org/vocab/InC-RUU/1.0/"));
        orphan.Iiif!.RequiredStatement.Should().StartWith("We believe this material is still protected by copyright until 2039");
        orphan.ByRestriction.Select(o => o.Cells.Single().Value).Should().Equal("1", "3", "3", "4", "5");
    }

    [Fact]
    public void External_Id_Schemes_Are_Collected_From_Every_Value()
    {
        Reference().ExternalIdSchemes.Should().Equal("emu-sprig", "emu-irn");
    }

    [Fact]
    public void Explorer_Json_Holds_Every_Pair_Including_Nothing_Set()
    {
        var profile = Leeds();
        var json = AccessConditionsReference.From(profile).ExplorerJson();
        using var explorer = JsonDocument.Parse(json);
        var outcomes = explorer.RootElement.GetProperty("outcomes");

        outcomes.EnumerateObject().Should().HaveCount(profile.RestrictionAxis.Values.Count + 1);
        foreach (var byStatement in outcomes.EnumerateObject())
        {
            byStatement.Value.EnumerateObject().Should().HaveCount(profile.Statements!.Values.Count + 1);
        }

        var tier = outcomes.GetProperty("PA1").GetProperty("inc-low-risk")[0];
        tier.GetProperty("type").GetString().Should().Be(Tier);
        tier.GetProperty("value").GetString().Should().Be("1");
        tier.GetProperty("label").GetString().Should().Be("Tier 1 - Open");

        outcomes.GetProperty("").GetProperty("")[0].GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);

        var statement = explorer.RootElement.GetProperty("statements").GetProperty("out-of-copyright");
        statement.GetProperty("column").GetString().Should().Be("public-domain");
        statement.GetProperty("rights").GetString().Should().Be("https://creativecommons.org/publicdomain/mark/1.0/");
        explorer.RootElement.GetProperty("statementType").GetString().Should().Be("copyright statement");
    }

    [Fact]
    public void Explorer_Json_Is_Safe_To_Write_Into_A_Script_Element()
    {
        var profile = Leeds();
        profile.Statements!.Values[0].Description = "</script><script>alert(1)</script>";

        AccessConditionsReference.From(profile).ExplorerJson().Should().NotContain("<");
    }

    [Fact]
    public void Csv_Has_A_Header_And_A_Row_Per_Statement()
    {
        var profile = Leeds();
        var lines = AccessConditionsReference.From(profile).StatementsCsv()
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        lines.Should().HaveCount(profile.Statements!.Values.Count + 1);
        lines[0].Should().Be(
            "Key,Copyright Statement,Short label,Category,When to use," +
            "Access Tier at PA1,Access Tier at PA2,Access Tier at PA3,Access Tier at PA4,Access Tier at PA unassessed," +
            "Rights statement,Rights statement URI,Public text,emu-sprig,emu-irn");
        lines[1].Should().Be(
            "out-of-copyright,Out of Copyright: Public Domain,Out of copyright,Out of Copyright (Public Domain),," +
            "0,3,3,4,5," +
            $"{RightsStatement.GetShortLabel(new Uri("https://creativecommons.org/publicdomain/mark/1.0/"))}," +
            "https://creativecommons.org/publicdomain/mark/1.0/,This material is out of copyright.,SPRIG-166,593");
    }

    [Fact]
    public void Csv_Quotes_Fields_And_Defuses_Formulas()
    {
        var profile = Leeds();
        var first = profile.Statements!.Values[0];
        first.Description = "Says \"this\", and that";
        first.ShortLabel = "=HYPERLINK(\"http://example.org\")";

        var row = AccessConditionsReference.From(profile).StatementsCsv().Split("\r\n")[1];

        row.Should().Contain(",\"Says \"\"this\"\", and that\",");
        row.Should().Contain(",\"'=HYPERLINK(\"\"http://example.org\"\")\",");
    }

    [Fact]
    public void Standard_Profile_Has_Restrictions_And_Nothing_Derived()
    {
        var reference = AccessConditionsReference.From(AccessConditionProfile.Simple(AccessRestriction.All));

        reference.Statements.Should().BeNull();
        reference.Restrictions.Should().HaveCount(AccessRestriction.All.Count);
        reference.StatementRows.Should().BeEmpty();
        reference.Matrices.Should().BeEmpty();
        reference.Outcome("Open", null).Should().BeEmpty();
        reference.ExplorerJson().Should().Be("null");
        reference.StatementsCsv().Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-12-02-draft", "access-conditions-2026-12-02-draft.csv")]
    [InlineData(null, "access-conditions.csv")]
    [InlineData("../v1\r\nX: y", "access-conditions-..v1Xy.csv")]
    public void Csv_File_Name_Uses_Only_Safe_Characters_Of_The_Version(string? version, string expected)
    {
        AccessConditionsModel.FileName(version).Should().Be(expected);
    }
}
