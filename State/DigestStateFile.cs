public sealed class DigestStateFile(string directory, string encryptionKey)
{
    internal string EncryptionKey => encryptionKey;
    internal static string PathFor(string directory) => Path.Combine(directory, "state.json");

    public StateOfWorld Load()
    {
        var path = PathFor(directory);
        return File.Exists(path)
            ? StateStore.DeserializeFromStorage(File.ReadAllText(path), encryptionKey)
            : new StateOfWorld();
    }

    public void Save(StateOfWorld state)
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, StateStore.SerializeForStorage(state, encryptionKey));
        File.Move(temporary, path, true);
    }
}
