using Homealo.Clipboard;
using Homealo.Core;
using Microsoft.Data.Sqlite;

namespace Homealo.Modules.Tests;

public sealed class ClipboardRepositoryTests
{
    [Test]
    public async Task RepositoryDedupsBumpsToTopRespectsPinsAndCleansExpired()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-clip-repo-").FullName;
        try
        {
            var db = new HomealoDatabase(Path.Combine(tmpDir, "clip.db"));
            var repo = new ClipboardRepository(db);

            DateTimeOffset t0 = DateTimeOffset.FromUnixTimeSeconds(1798000000);
            ClipboardItem a = repo.AddOrBump("hello world", "初始备注", "PC-A", t0);
            ClipboardItem b = repo.AddOrBump("https://pull-flv-f11.douyinliving.com/live/s1.flv?expire=1797000000", "已过期直播", "PC-A", t0.AddSeconds(10));
            ClipboardItem c = repo.AddOrBump("https://pull-flv-f11.douyinliving.com/live/s2.flv?expire=1799000000", "有效直播", "Android", t0.AddSeconds(20));

            // Re-adding exact text "hello world" without note bumps it to top while preserving old note
            ClipboardItem aBumped = repo.AddOrBump("hello world", null, "PC-B", t0.AddSeconds(30));
            await Assert.That(aBumped.Id).IsEqualTo(a.Id);
            await Assert.That(aBumped.Note).IsEqualTo("初始备注");

            List<ClipboardItem> ordered = repo.GetAll();
            await Assert.That(ordered.Count).IsEqualTo(3);
            await Assert.That(ordered[0].Id).IsEqualTo(a.Id);

            // Pinning item c puts it above aBumped even though aBumped is newer
            repo.TogglePin(c.Id, true);
            ordered = repo.GetAll();
            await Assert.That(ordered[0].Id).IsEqualTo(c.Id);
            await Assert.That(ordered[0].IsPinned).IsTrue();

            // DeleteExpired at t0+60 removes ONLY b (expire=1797000000 < 1798000060)
            (int removed, string[] removedIds) = repo.DeleteExpired(t0.AddSeconds(60));
            await Assert.That(removed).IsEqualTo(1);
            await Assert.That(removedIds).IsEquivalentTo([b.Id]);
            await Assert.That(repo.GetAll().Count).IsEqualTo(2);

            db.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task LegacyHistoryJsonImportIsIdempotentAndExportRoundtrips()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-clip-import-").FullName;
        try
        {
            var db = new HomealoDatabase(Path.Combine(tmpDir, "import.db"));
            var repo = new ClipboardRepository(db);

            const string sampleJson = """
                [
                  {"id":"id1","text":"https://pull-flv-f11.douyinliving.com/thirdgame/s1.flv?expire=1798727355","note":"主播A","createdAt":"2026-12-24T15:59:10Z"},
                  {"id":"id2","text":"https://pull-flv-f11.douyinliving.com/thirdgame/s1.flv?expire=1798727355","createdAt":"2026-12-24T15:58:10Z"},
                  {"id":"id3","text":"https://pull-flv-q1.douyincdn.com/thirdgame/s2.flv?wsTime=6b1034d3&keeptime=00093a80","createdAt":"2026-12-02T15:14:20Z"}
                ]
                """;

            ClipboardImportResultDto first = repo.ImportLegacyHistoryJson(sampleJson);
            await Assert.That(first.Imported).IsEqualTo(2);
            await Assert.That(first.Skipped).IsEqualTo(1); // exact text dedup
            await Assert.That(first.TotalAfter).IsEqualTo(2);

            // Second import of same file skips all duplicates
            ClipboardImportResultDto second = repo.ImportLegacyHistoryJson(sampleJson);
            await Assert.That(second.Imported).IsEqualTo(0);
            await Assert.That(second.Skipped).IsEqualTo(3);

            string exported = repo.ExportLegacyHistoryJson();
            await Assert.That(exported).Contains("主播A");
            await Assert.That(exported).Contains("wsTime=6b1034d3");

            db.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
