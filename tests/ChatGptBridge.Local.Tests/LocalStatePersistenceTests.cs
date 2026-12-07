using System.Text.Json;
using ChatGptBridge.LocalShared;
using Xunit;

public sealed class LocalStatePersistenceTests
{
    [Fact]
    public void Protected_store_preserves_pending_then_enrolled_identity_and_read_only_project()
    {
        var directory = Path.Combine(Path.GetTempPath(), "chatgptbridge-local-tests", Guid.NewGuid().ToString("N"));
        var store = new ProtectedStore<LocalState>(directory, "settings.dpapi");
        var credential = new LocalDeviceCredential(new string('a', 32), new string('b', 64));
        var profile = new CompanyProfile("https://192.168.0.40:54643", "test certificate", new string('c', 64));
        var pending = new EnrollmentFile(1, profile, new string('d', 64), DateTimeOffset.UtcNow.AddHours(1), "pilot-test");
        var state = new LocalState
        {
            Profile = profile, Credential = credential, PendingEnrollment = pending,
            Catalog = new LocalState().Catalog.WithAddedProject(directory, "Pilot test")
        };
        try
        {
            store.Save(state);
            var attempted = store.Load()!;
            Assert.Equal(pending, attempted.PendingEnrollment);
            Assert.Equal(credential, attempted.Credential);
            Assert.False(attempted.Enrolled);
            store.Save(attempted with { Enrolled = true, PendingEnrollment = null });
            var enrolled = new ProtectedStore<LocalState>(directory, "settings.dpapi").Load()!;
            Assert.True(enrolled.Enrolled);
            Assert.Null(enrolled.PendingEnrollment);
            Assert.Equal(credential, enrolled.Credential);
            Assert.Equal(state.Catalog.GetProjects().Single(), enrolled.Catalog.GetProjects().Single());
            Assert.False(enrolled.Catalog.GetProjects().Single().WritesEnabled);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Enrollment_state_serializes_without_cloud_deployment(bool enrolled)
    {
        var credential = new LocalDeviceCredential(new string('a', 32), new string('b', 64));
        var state = new LocalState
        {
            Profile = new("https://192.168.0.40:54643", "test certificate", new string('c', 64)),
            Credential = credential,
            Enrolled = enrolled
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(state, LocalJson.Options);
        var restored = JsonSerializer.Deserialize<LocalState>(json, LocalJson.Options)!;
        Assert.Equal(credential, restored.Credential);
        Assert.Equal(enrolled, restored.Enrolled);
        Assert.Equal(state.Profile, restored.Profile);
        Assert.Empty(restored.Catalog.GetProjects());
    }
}
