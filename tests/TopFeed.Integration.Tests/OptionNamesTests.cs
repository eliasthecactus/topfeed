using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class OptionNamesTests
{
    [Fact]
    public async Task A_dropdown_value_is_shown_by_the_name_of_its_option()
    {
        await using var p = await Pipeline.CreateAsync();
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            db.TopdeskOptions.Add(new TopdeskOptionEntity { FieldId = "activity", OptionId = "9344f0f2-f3d4-47e3-9822-3b56a415d8bc", Name = "Active", SeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var names = await new OptionNames(p.DbFactory).GetAsync();

        Assert.Equal("Active", names.Text("activity", "9344f0f2-f3d4-47e3-9822-3b56a415d8bc"));
        Assert.Equal("Active", names.Text("Activity", " 9344F0F2-F3D4-47E3-9822-3B56A415D8BC "));
        Assert.True(names.IsOption("activity", "9344f0f2-f3d4-47e3-9822-3b56a415d8bc"));
        // Another field, a plain text or nothing: shown as it is.
        Assert.Equal("9344f0f2-f3d4-47e3-9822-3b56a415d8bc", names.Text("status", "9344f0f2-f3d4-47e3-9822-3b56a415d8bc"));
        Assert.Equal("HP", names.Text("activity", "HP"));
        Assert.Null(names.Text("activity", null));
        Assert.False(names.IsOption("activity", "HP"));
    }
}
