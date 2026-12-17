using System.Security.Cryptography;
using CallJot.Transcription;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class ModelLibraryTests
{
    [TestMethod]
    public async Task NegotiationDistinguishesUnavailableModelsFromTranscriptionOnlyTurboVariants()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var library = new ModelLibrary(root.FullName, root.FullName);
            var needed = SpeechFeatures.Cancellation | SpeechFeatures.Captions | SpeechFeatures.SplitChannels;
            Assert.IsNull(library.Negotiate(needed));
            var path = Path.Combine(root.FullName, "source");
            byte[] bytes = [5, 6, 7];
            File.WriteAllBytes(path, bytes);
            foreach (var id in new[] { "base", "large-v3-turbo", "large-v3-turbo-q5_0", "large-v3" })
            {
                var model = WithContent(id, bytes);
                await library.UseAsync(model, false, false, path, new Progress<long>(), default);
                var result = library.Negotiate(needed)!;
                Assert.AreEqual(TimingPrecision.Segment, result.Timing);
                Assert.IsTrue(result.Languages.Contains("zh"));
                Assert.AreEqual(id != "base", result.Languages.Contains("yue"));
                Assert.AreEqual(id is "base" or "large-v3", library.Negotiate(needed | SpeechFeatures.EnglishTranslation) != null);
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void CatalogueUsesMultilingualFilesAndMatchingOfficialAndMirrorUrls()
    {
        var expected = new[] { "tiny", "base", "small", "medium", "large-v3-turbo", "large-v3", "tiny-q5_1" };
        foreach (var id in expected)
        {
            var model = WhisperModel.All.Single(item => item.Id == id);
            Assert.AreEqual($"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{id}.bin", model.Url(false));
            Assert.AreEqual($"https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/ggml-{id}.bin", model.Url(true));
        }
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var digests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in WhisperModel.All)
        {
            Assert.DoesNotContain(".en", model.FileName);
            Assert.IsTrue(files.Add(model.FileName));
            Assert.HasCount(32, Convert.FromHexString(model.Sha256));
            Assert.IsTrue(digests.Add(model.Sha256));
        }
        Assert.AreEqual(3095033483L, WhisperModel.All.Single(model => model.Id == "large-v3").Bytes);
    }

    [TestMethod]
    public async Task ImportPersistsChoiceWithoutReplacingBaseAndMissingSelectionRecovers()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string data = Path.Combine(root.FullName, "data");
            string bundled = Directory.CreateDirectory(Path.Combine(root.FullName, "Models")).FullName;
            string basePath = Path.Combine(bundled, WhisperModel.Base.FileName);
            File.WriteAllBytes(basePath, [7]);
            var models = new ModelLibrary(data, root.FullName);
            Assert.AreEqual(basePath, models.Find(models.Selected));

            byte[] bytes = [1, 3, 5, 7];
            var tiny = WithContent("tiny", bytes);
            var source = Path.Combine(root.FullName, "renamed.bin");
            File.WriteAllBytes(source, bytes);
            await models.UseAsync(tiny, false, false, source, new Progress<long>(), default);
            var reopened = new ModelLibrary(data, root.FullName);
            Assert.AreEqual("tiny", reopened.Selected.Id);
            string cached = Path.Combine(data, "Models", tiny.FileName);
            Assert.AreEqual(cached, reopened.Find(reopened.Selected));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(cached));
            File.Delete(cached);
            Assert.AreEqual(basePath, reopened.Find(reopened.Selected));
            Assert.AreEqual(WhisperModel.Base, new ModelLibrary(data, root.FullName).Selected);
            File.Delete(basePath);
            Assert.IsNull(reopened.Find(reopened.Selected));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task FailedVerificationOrImportCannotSwitchOrDamageWorkingModel()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string data = Path.Combine(root.FullName, "data");
            string bundled = Directory.CreateDirectory(Path.Combine(root.FullName, "Models")).FullName;
            var models = new ModelLibrary(data, root.FullName);
            var tiny = WithContent("tiny", [1, 2]);
            var small = WithContent("small", [3, 4]);
            File.WriteAllBytes(Path.Combine(bundled, tiny.FileName), [1, 2]);
            string wrong = Path.Combine(bundled, small.FileName);
            File.WriteAllBytes(wrong, [3, 5]);
            var progress = new Progress<long>();
            await models.UseAsync(tiny, false, false, null, progress, default);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => models.UseAsync(small, false, false, null, progress, default));
            Assert.IsTrue(models.IsInvalid(small));
            Assert.IsFalse(models.IsInvalid(tiny));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => models.UseAsync(tiny, false, false, wrong, progress, default));
            File.WriteAllBytes(wrong, [3, 4, 5]);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => models.UseAsync(tiny, false, false, wrong, progress, default));
            Assert.IsFalse(models.IsInvalid(tiny));
            Assert.AreEqual("tiny", new ModelLibrary(data, root.FullName).Selected.Id);
            File.WriteAllBytes(wrong, [3, 4]);
            await models.UseAsync(small, false, false, null, progress, default);
            Assert.IsFalse(models.IsInvalid(small));
            Assert.AreEqual("small", new ModelLibrary(data, root.FullName).Selected.Id);
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ModifiedModelIsRecheckedBeforeTranscriptionAndCancellationPreservesSelection()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string data = Path.Combine(root.FullName, "data");
            var models = new ModelLibrary(data, root.FullName);
            var tiny = WithContent("tiny", [1, 2]);
            string source = Path.Combine(root.FullName, "source.bin");
            File.WriteAllBytes(source, [1, 2]);
            await models.UseAsync(tiny, false, false, source, new Progress<long>(), default);
            var small = WithContent("small", [1, 2]);
            await Assert.ThrowsAsync<OperationCanceledException>(() => models.UseAsync(small, false, false, source,
                new Progress<long>(), new CancellationToken(true)));
            Assert.IsNull(models.Find(small));
            Assert.AreEqual("tiny", new ModelLibrary(data, root.FullName).Selected.Id);
            string path = await models.VerifiedPathAsync(models.Selected, default);
            var original = File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(path, [1, 3]);
            File.SetLastWriteTimeUtc(path, original.AddMinutes(1));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => models.VerifiedPathAsync(models.Selected, default));
            Assert.IsTrue(models.IsInvalid(tiny));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task StreamingRejectsOversizeAndShortContentEvenWithMatchingDigest()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string target = Path.Combine(root.FullName, "model.bin");
            byte[] bytes = [1, 2, 3];
            string digest = Convert.ToHexString(SHA256.HashData(bytes));
            foreach (var expected in new[] { 2L, 4L })
            {
                using var source = new MemoryStream(bytes);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => WhisperModel.InstallAsync(source, target,
                    digest, new Progress<long>(), default, expected));
                Assert.IsEmpty(root.GetFiles());
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task RuntimeImportRejectsUntrustedBinariesWithoutChangingSelection()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "untrusted.nupkg");
            File.WriteAllBytes(path, [1, 2, 3]);
            var model = new ModelLibrary(root.FullName, root.FullName);
            foreach (var package in RuntimePackage.All)
            {
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => package.InstallAsync(root.FullName, path, new Progress<long>(), default));
                Assert.IsFalse(package.Installed(root.FullName));
                Assert.IsNull(model.Preferred);
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void RecommendationsSeparateSharedMemoryAndHonorFreeSpaceAndLanguage()
    {
        const long gib = 1L << 30;
        var pc = new InferenceHardware(9 * gib, 4 * gib, "Vulkan", true, [new("shared", 128 * 1024 * 1024, 12 * gib)]);
        Assert.AreEqual("small", pc.Recommend(true, _ => false)!.Id);
        Assert.AreEqual("base", pc.Recommend(false, _ => false)!.Id);
        var gpu = pc with { Devices = [new("dedicated", 8 * gib, 12 * gib)] };
        Assert.AreEqual("large-v3-turbo", gpu.Recommend(true, _ => false)!.Id);
        Assert.AreEqual("small", (gpu with { Accelerated = false }).Recommend(true, _ => false)!.Id);
        Assert.IsNull((pc with { Free = 0 }).Recommend(true, _ => false));
        Assert.AreEqual("base", (pc with { Free = 0 }).Recommend(true, m => m.Id == "base")!.Id);
    }

    private sealed class DownloadSource(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [TestMethod]
    [DataRow("resume")]
    [DataRow("changed")]
    [DataRow("ignored")]
    [DataRow("corrupt")]
    public async Task InterruptedModelDownloadChecksRangeValidatorAndWholeDigest(string mode)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            var model = WithContent("tiny", bytes);
            var target = Path.Combine(root.FullName, model.FileName);
            File.WriteAllBytes(target, [9]);
            var progress = new Progress<long>();
            int calls = 0;
            using var handler = new DownloadSource(request =>
            {
                calls++;
                bool range = calls == 2;
                Assert.AreEqual(range, request.Headers.Range != null);
                if (range)
                {
                    Assert.AreEqual(2L, request.Headers.Range!.Ranges.Single().From);
                    Assert.AreEqual("\"a\"", request.Headers.IfRange!.EntityTag!.Tag);
                }
                bool partial = range && mode != "ignored";
                var reply = new HttpResponseMessage(partial ? System.Net.HttpStatusCode.PartialContent : System.Net.HttpStatusCode.OK);
                reply.Headers.ETag = new(mode == "changed" && range ? "\"b\"" : "\"a\"");
                reply.Content = new ByteArrayContent(calls == 1 ? bytes[..2] : partial ? mode == "corrupt" ? [8, 8] : bytes[2..] : bytes);
                if (calls == 1) reply.Content.Headers.ContentLength = 4;
                if (partial) reply.Content.Headers.ContentRange = new(2, 3, 4);
                return reply;
            });
            Task Fetch() => model.DownloadAsync(target, false, progress, default, handler);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(Fetch);
            CollectionAssert.AreEqual(new byte[] { 9 }, File.ReadAllBytes(target));
            if (mode == "corrupt") await Assert.ThrowsExactlyAsync<InvalidDataException>(Fetch);
            else await Fetch();
            Assert.AreEqual(mode == "changed" ? 3 : 2, calls);
            CollectionAssert.AreEqual(mode == "corrupt" ? new byte[] { 9 } : bytes, File.ReadAllBytes(target));
            Assert.IsFalse(File.Exists(target + ".partial"));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task RemovingUserCopyPreservesBundledModelAndLockedFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var library = new ModelLibrary(Path.Combine(root.FullName, "data"), root.FullName);
            var bundled = Path.Combine(Directory.CreateDirectory(Path.Combine(root.FullName, "Models")).FullName, WhisperModel.Base.FileName);
            File.WriteAllBytes(bundled, [1,2]);
            var model = WithContent("base", [1,2]);
            await library.UseAsync(model, false, false, bundled, new Progress<long>(), default);
            using (File.OpenRead(library.Find(model)!)) Assert.ThrowsExactly<IOException>(() => library.Remove(model));
            library.Remove(model);
            Assert.AreEqual(bundled, library.Find(model));
            Assert.IsFalse(library.CanRemove(model));
        }
        finally { root.Delete(true); }
    }

    private static WhisperModel WithContent(string id, byte[] bytes) => WhisperModel.All.Single(model => model.Id == id) with
    {
        Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
    };
}
