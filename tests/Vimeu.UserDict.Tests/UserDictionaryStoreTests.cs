using System.Text;
using Vimeu.UserDict;
using Xunit;

namespace Vimeu.UserDict.Tests;

public sealed class UserDictionaryStoreTests : IDisposable
{
    private readonly string _dir;

    public UserDictionaryStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"vimeu-userdict-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void MissingDirectoryLoadsEmptySnapshot()
    {
        var store = new UserDictionaryStore(_dir);
        UserDictionaryStore.Snapshot snap = store.Load();
        Assert.True(snap.IsEmpty);
    }

    [Fact]
    public void WordsCollocationsAndConnectionsRoundTrip()
    {
        var store = new UserDictionaryStore(_dir);

        var words = new Dictionary<WordKey, WordEdit>
        {
            [new("はし", "箸")] = new("はし", "箸", 1200, false, 100),
            [new("はし", "橋")] = new("はし", "橋", null, true, 200),
            [new("あおい", "青い")] = new("あおい", "青い", -50, false, 300), // clamped to 0
        };
        store.SaveWords(words);

        var colls = new Dictionary<CollocationKey, CollocationEdit>
        {
            [new("皮", "剥く")] = new("皮", "剥く", CollocationPolarity.Positive, 10),
            [new("川", "剥く")] = new("川", "剥く", CollocationPolarity.Negative, 20),
        };
        store.SaveCollocations(colls);

        var conns = new Dictionary<ConnectionKey, ConnectionEdit>
        {
            [new("BOS/EOS,*,*", "名詞,一般,*")] = new("BOS/EOS,*,*", "名詞,一般,*", 500, false, 1),
            [new("名詞,一般,*", "助詞,格助詞,*")] = new("名詞,一般,*", "助詞,格助詞,*", null, true, 2),
        };
        store.SaveConnections(conns);

        UserDictionaryStore.Snapshot loaded = store.Load();
        Assert.Equal(3, loaded.Words.Count);
        Assert.Equal(1200, loaded.Words[new("はし", "箸")].Cost);
        Assert.Null(loaded.Words[new("はし", "橋")].Cost);
        Assert.True(loaded.Words[new("はし", "橋")].Disabled);
        Assert.Equal(0, loaded.Words[new("あおい", "青い")].Cost);

        Assert.Equal(2, loaded.Collocations.Count);
        Assert.Equal(CollocationPolarity.Positive, loaded.Collocations[new("皮", "剥く")].Polarity);
        Assert.Equal(CollocationPolarity.Negative, loaded.Collocations[new("川", "剥く")].Polarity);

        Assert.Equal(2, loaded.Connections.Count);
        Assert.Equal(500, loaded.Connections[new("BOS/EOS,*,*", "名詞,一般,*")].EffectiveCost);
        Assert.Equal(UserDictConstants.ForbiddenConnectionCost, loaded.Connections[new("名詞,一般,*", "助詞,格助詞,*")].EffectiveCost);
    }

    [Fact]
    public void LegacyThreeColumnCollocationLoadsAsPositiveWithCrlf()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "user_collocation.tsv");
        File.WriteAllText(path, "left\tright\tupdated_at\r\n皮\t剥く\t12345\r\n", new UTF8Encoding(false));

        var store = new UserDictionaryStore(_dir);
        UserDictionaryStore.Snapshot snap = store.Load();
        Assert.Single(snap.Collocations);
        CollocationEdit edit = snap.Collocations[new("皮", "剥く")];
        Assert.Equal(CollocationPolarity.Positive, edit.Polarity);
        Assert.Equal(12345, edit.UpdatedAt);
    }

    [Fact]
    public void RejectsTabOrNewlineInFields()
    {
        var store = new UserDictionaryStore(_dir);
        var bad = new Dictionary<WordKey, WordEdit>
        {
            [new("は\tし", "橋")] = new("は\tし", "橋", 1000, false),
        };
        Assert.Throws<UserDictionaryStoreException>(() => store.SaveWords(bad));
    }
}
