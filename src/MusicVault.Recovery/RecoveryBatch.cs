namespace MusicVault;

public enum RecoveryAction
{
    Copy, Rename, Move, MoveRename, HardLink, Quarantine
}
public sealed record RecoveryItem(Guid Id, long Entry, RecoveryAction Action, ApprovedRoot From, ApprovedRoot To,
    string Source, string Target, string Expected, string Digests, Proof Original, Proof? Occupant, bool Reserved, bool CopyFirst = false, long ArchiveId = 0)
{
    public string Description => ArchiveId == 0 ? Action.ToString() : "Extract copy";
    public bool Moves => Action is not (RecoveryAction.Copy or RecoveryAction.HardLink);
    public bool NativeMove => Moves && !CopyFirst && ProtectedFiles.SameVolume(From, To);
    public long Bytes => Original.Stamp.Size;
    public long Space => NativeMove || Action == RecoveryAction.HardLink ? 0 : Bytes;
    string Store(ApprovedRoot root, string name) => Path.Combine(root.Path, ScanFiles.RecoveryFolder, Id.ToString("N"), name);
    public string Stage => Store(To, "staged");
    public string Backup => Occupant == null ? "" : Store(To, "original");
    public string Park => Store(From, "retained");
}

public record RecoveryResult(string State, string Detail);

public sealed class RecoveryBatch(IReadOnlyList<RecoveryItem> items, Action<RecoveryItem, string, Proof?> journal)
{
    static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    readonly Dictionary<Guid, Proof> staged = [];
    readonly HashSet<Guid> backed = [], published = [], parked = [];
    readonly HashSet<string> moving = items.Where(i => i.NativeMove).Select(i => i.Source).ToHashSet(Paths);

    static void Absent(string path)
    {
        if (ProtectedFiles.Exists(path))
            throw new IOException("Path already occupied: " + path);
    }
    static void Verify(string path, Proof expected, CancellationToken token = default, string digests = "") =>
        ProtectedFiles.Check(expected, ProtectedFiles.Inspect(path, digests, token));

    public void Validate(PathPins pins, CancellationToken token)
    {
        var destinations = items.Select(i => i.Target).ToHashSet(Paths);
        if (items.Count == 0 || destinations.Count != items.Count)
            throw new IOException("Empty selection or conflicting destinations.");
        foreach (var volume in items.GroupBy(i => Path.GetPathRoot(i.Target), Paths))
            ProtectedFiles.Space(volume.First().To.Path, volume.Sum(i => i.Space));
        var sources = new HashSet<string>(Paths);
        foreach (var i in items)
        {
            token.ThrowIfCancellationRequested();
            if (i.Moves && (!sources.Add(i.Source) || i.Reserved && (!i.NativeMove || !destinations.Contains(i.Source))))
                throw new IOException("Source required elsewhere. Choose Copy or include the full cycle.");
            if (i.Source == i.Target || Paths.Equals(i.Source, i.Target) && !i.NativeMove)
                throw new IOException("Choose an explicit rename for a case-only correction.");
            if (i.Action == RecoveryAction.HardLink && (!ProtectedFiles.SameVolume(i.From, i.To) ||
               i.Source.StartsWith(@"\\") || new DriveInfo(Path.GetPathRoot(i.Target)!).DriveFormat != "NTFS"))
                throw new IOException("Hard links require one local NTFS volume.");
            Pin(i, pins, false);
            Verify(i.Source, i.Original, token, i.Digests);
            if (i.Occupant != null)
                Verify(i.Target, i.Occupant, token);
            else if (!moving.Contains(i.Target))
                Absent(i.Target);
            Absent(i.Stage);
            if (i.Occupant != null)
                Absent(i.Backup);
            if (i.Moves && !i.NativeMove)
                Absent(i.Park);
        }
    }

    static void Pin(RecoveryItem i, PathPins pins, bool create, bool undo = false)
    {
        if (!undo || i.ArchiveId == 0)
            pins.Validate(i.From, i.Source);
        pins.Validate(i.To, i.Target, create);
        pins.Validate(i.To, i.Stage, create);
        if (i.Occupant != null)
            pins.Validate(i.To, i.Backup, create);
        if (i.Moves && !i.NativeMove)
            pins.Validate(i.From, i.Park, create);
    }

    void Transfer(RecoveryItem i, string step, string from, string to, Proof proof, Action observe, CancellationToken token = default)
    {
        journal(i, step + " intent", proof);
        ProtectedFiles.Move(from, to, proof, token, observe);

        Verify(to, proof);
        journal(i, step, proof);
    }

    public RecoveryResult Apply(CancellationToken token)
    {
        using var pins = new PathPins();
        bool partial = false;
        try
        {
            Validate(pins, token);
            foreach (var i in items.OrderBy(x => x.NativeMove))
            {
                token.ThrowIfCancellationRequested();
                journal(i, "Stage intent", i.Original);
                Pin(i, pins, true);
                if (i.NativeMove)
                {
                    ProtectedFiles.Move(i.Source, i.Stage, i.Original, token, () => staged[i.Id] = i.Original);

                }
                else if (i.Action == RecoveryAction.HardLink)
                    ProtectedFiles.Link(i.Source, i.Stage, i.Original);
                else
                    ProtectedFiles.Copy(i.Source, i.Stage, i.Original, token);
                journal(i, "Staged", null);
                var proof = ProtectedFiles.Inspect(i.Stage, i.Digests, token);
                if (proof.Sha256 != i.Original.Sha256 || proof.Stamp.Size != i.Bytes ||
                   proof.Stamp.Created != i.Original.Stamp.Created || proof.Stamp.Modified != i.Original.Stamp.Modified ||
                   proof.Attributes != i.Original.Attributes)
                    throw new IOException("Staged content or metadata differs.");
                if (i.NativeMove || i.Action == RecoveryAction.HardLink)
                    ProtectedFiles.Check(i.Original, proof);
                staged[i.Id] = proof;
                journal(i, "StagedVerified", proof);
            }
            foreach (var i in items)
            {
                token.ThrowIfCancellationRequested();
                if (!i.NativeMove)
                    Verify(i.Source, i.Original, token, i.Digests);
                if (i.Occupant != null && !moving.Contains(i.Target))
                    Transfer(i, "BackupCommitted", i.Target, i.Backup, i.Occupant, () => backed.Add(i.Id), token);
                Transfer(i, "DestinationCommitted", i.Stage, i.Target, staged[i.Id], () => published.Add(i.Id), token);
                Verify(i.Target, staged[i.Id], token, i.Digests);
                journal(i, "DestinationVerified", staged[i.Id]);
            }
            foreach (var i in items.Where(i => i.Moves && !i.NativeMove))
            {
                try
                {
                    using var hold = ProtectedFiles.Hold(i.Target, staged[i.Id]);
                    Transfer(i, "SourceRetained", i.Source, i.Park, i.Original, () => parked.Add(i.Id));
                }
                catch (Exception e) when (!parked.Contains(i.Id))
                {
                    Verify(i.Target, staged[i.Id]);
                    partial = true;
                    journal(i, "CopiedNotMoved " + e.Message, null);
                }
            }
            return partial ? new("CopiedNotMoved", "Check source paths in history.") : new("Completed", "All destinations verified.");
        }
        catch (Exception e)
        {
            try
            {
                Reverse("Rollback");
            }
            catch (Exception rollback) { return new("NeedsReconciliation", e.Message + " · " + rollback.Message); }
            return new(e is OperationCanceledException ? "Cancelled" : "Failed", e.Message);
        }
    }

    void Reverse(string action)
    {
        foreach (var i in items.Reverse().Where(i => published.Contains(i.Id)))
            Transfer(i, action + " quarantine", i.Target, i.Stage, staged[i.Id], () => { });
        foreach (var i in items.Where(i => backed.Contains(i.Id)))
            Transfer(i, action + " restore", i.Backup, i.Target, i.Occupant!, () => { });
        foreach (var i in items.Where(i => parked.Contains(i.Id)))
            Transfer(i, action + " unpark", i.Park, i.Source, i.Original, () => { });
        foreach (var i in items.Where(i => i.NativeMove && staged.ContainsKey(i.Id)))
            Transfer(i, action + " return", i.Stage, i.Source, i.Original, () => { });
    }

    public RecoveryResult Undo(IReadOnlyDictionary<Guid, Proof> verified, ISet<Guid> retained, Action begin)
    {
        using var pins = new PathPins();
        foreach (var i in items)
        {
            Pin(i, pins, false, true);
            pins.Pin(Path.GetDirectoryName(i.Stage)!);
            Absent(i.Stage);
            Verify(i.Target, verified[i.Id]);
            staged.Add(i.Id, verified[i.Id]);
            published.Add(i.Id);
            if (i.Occupant != null && !moving.Contains(i.Target))
            {
                Verify(i.Backup, i.Occupant);
                backed.Add(i.Id);
            }
            if (retained.Contains(i.Id))
            {
                Verify(i.Park, i.Original);
                parked.Add(i.Id);
            }
            if ((i.NativeMove || retained.Contains(i.Id)) && !items.Any(x => Paths.Equals(x.Target, i.Source)))
                Absent(i.Source);
        }
        begin();
        try
        {
            foreach (var i in items.Where(i => i.NativeMove || retained.Contains(i.Id)))
                pins.Validate(i.From, i.Source, true);
            Reverse("Undo");
            return new("Undone", "Restored original paths. Copies retained in quarantine.");
        }
        catch (Exception e) { return new("NeedsReconciliation", e.Message); }
    }
}
