using Stagecast.Core.Configuration;
using Stagecast.Core.Input;

namespace Stagecast.Core.Tests;

public class ClickerKeyMapTests
{
    [Fact]
    public void Default_map_behaves_as_the_fixed_keys()
    {
        for (int key = 1; key < 255; key++)
        {
            Assert.Equal(ClickerKeys.Map(key), ClickerKeyMap.Default.Map(key));
            Assert.Equal(ClickerKeys.Map(key, shift: true), ClickerKeyMap.Default.Map(key, shift: true));
            Assert.Equal(ClickerKeys.IsGlobalKey(key), ClickerKeyMap.Default.IsGlobalKey(key));
        }
    }

    [Fact]
    public void Adding_a_key_moves_it_from_its_old_command()
    {
        var map = ClickerKeyMap.Default.With(ClickerCommand.Blackout, ClickerKeys.PageDown);
        Assert.Equal(ClickerCommand.Blackout, map.Map(ClickerKeys.PageDown));
        Assert.DoesNotContain(ClickerKeys.PageDown, map.KeysFor(ClickerCommand.Next));
    }

    [Fact]
    public void Removed_keys_stay_removed_and_an_empty_command_stays_empty()
    {
        var map = ClickerKeyMap.Default.Without(ClickerCommand.Restart, ClickerKeys.F5);
        Assert.Empty(map.KeysFor(ClickerCommand.Restart));
        Assert.Equal(ClickerCommand.None, map.Map(ClickerKeys.F5));
    }

    [Fact]
    public void Esc_and_modifiers_cannot_be_assigned()
    {
        foreach (int key in new[] { 0x1B, 0x10, 0x11, 0x12, 0x5B, 0xA2, 0, 255 })
            Assert.Equal(ClickerCommand.None, ClickerKeyMap.Default.With(ClickerCommand.Next, key).Map(key));
    }

    [Fact]
    public void Added_media_keys_work_globally_and_added_letters_do_not()
    {
        var map = ClickerKeyMap.Default.With(ClickerCommand.Next, 0xAF).With(ClickerCommand.Previous, 0x57);
        Assert.True(map.IsGlobalKey(0xAF));
        Assert.False(map.IsGlobalKey(0x57));
    }

    [Fact]
    public void Chosen_keys_survive_saving_and_loading()
    {
        string root = Path.Combine(Path.GetTempPath(), "stagecast-clicker-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(new AppPaths(root).ConfigFile, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            store.Save(new AppConfig { Clicker = new ClickerConfig { Next = [0xAF], Restart = [] } });
            var loaded = store.Load().Config.Clicker;
            Assert.Equal([0xAF], loaded.Next!);
            Assert.Empty(loaded.Restart!);
            Assert.Null(loaded.Previous);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
