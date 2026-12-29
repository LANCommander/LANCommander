using LANCommander.Server.Data.Models;
using LANCommander.Server.Services;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// Saving a user from the admin edit page writes its custom fields through <see cref="UserService.UpdateAsync"/>.
/// </summary>
[Collection("Application")]
public class UserServiceCustomFieldTests(ApplicationFixture fixture) : DalTest(fixture)
{
    private async Task<User> LoadAsync(Guid userId) =>
        await GetService<UserService>()
            .Include(u => u.CustomFields!)
            .FirstOrDefaultAsync(u => u.Id == userId);

    private static Dictionary<string, string> Fields(User user) =>
        user.CustomFields!.ToDictionary(cf => cf.Name, cf => cf.Value);

    [Fact]
    public async Task CustomFieldsAreAddedUpdatedAndRemoved()
    {
        var userService = GetService<UserService>();

        var created = await userService.AddAsync(new User { UserName = Unique("user"), Approved = true });

        // Add, as the edit page does: new rows have no id
        var user = await LoadAsync(created.Id);
        user.CustomFields!.Add(new UserCustomField { Name = "Steam.Id", Value = "1234" });
        user.CustomFields.Add(new UserCustomField { Name = "Discord", Value = "someone" });
        user.CustomFields.Add(new UserCustomField { Name = "  ", Value = "ignored" });
        await userService.UpdateAsync(user);

        // Saving the same page again must not duplicate the rows it added
        await userService.UpdateAsync(user);

        Fields(await LoadAsync(created.Id)).ShouldBe(new Dictionary<string, string>
        {
            ["Steam.Id"] = "1234",
            ["Discord"] = "someone",
        }, ignoreOrder: true);

        // Edit one value, rename one, remove nothing else
        user = await LoadAsync(created.Id);
        user.CustomFields!.Single(cf => cf.Name == "Steam.Id").Value = "5678";
        user.CustomFields.Single(cf => cf.Name == "Discord").Name = "Discord.Name";
        await userService.UpdateAsync(user);

        Fields(await LoadAsync(created.Id)).ShouldBe(new Dictionary<string, string>
        {
            ["Steam.Id"] = "5678",
            ["Discord.Name"] = "someone",
        }, ignoreOrder: true);

        // Remove one
        user = await LoadAsync(created.Id);
        user.CustomFields!.Remove(user.CustomFields.Single(cf => cf.Name == "Discord.Name"));
        await userService.UpdateAsync(user);

        Fields(await LoadAsync(created.Id)).Keys.ShouldBe(["Steam.Id"]);

        // A save from somewhere that didn't load custom fields leaves them alone
        var withoutFields = await userService.GetAsync(created.Id);
        withoutFields.CustomFields.ShouldBeNull();
        withoutFields.Alias = "Renamed";
        await userService.UpdateAsync(withoutFields);

        Fields(await LoadAsync(created.Id)).Keys.ShouldBe(["Steam.Id"]);

        await userService.DeleteAsync(created);
    }
}
