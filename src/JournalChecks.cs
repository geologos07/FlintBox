// SPDX-License-Identifier: MPL-2.0
using System.Collections.Specialized;
using System.IO;
using System.Windows.Controls;

namespace FlintBox;

internal sealed partial class JournalWindow
{
    private static bool Failed([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        Console.Error.WriteLine($"Journal self-test failed at assertion line {line}.");
        return false;
    }

    internal static bool Check()
    {
        if (!CheckRowUpdates()) return Failed();
        static string Token() => Guid.NewGuid().ToString("N");
        string input = Token(), credential = Token()+" "+Token(), bearer = Token(), fragment = Token();
        string path = Token(), uuid = Guid.NewGuid().ToString(), wire = Token(), query = Token();
        string userInfo = Token()+":"+Token();
        var sanitizer = new JournalSanitizer(input);
        var openWrt = JournalParser.Parse(
            "Fri Dec 18 08:15:25 2026 daemon.warn dnsmasq-dhcp[4123]: DHCPACK(br-lan) 192.0.2.7",
            sanitizer, kernel: false);
        var kernel = JournalParser.Parse("<4>[   42.025000] xhci: USB warning", sanitizer, kernel: true);
        if (openWrt.Source != "dnsmasq-dhcp" || openWrt.Level != JournalLevel.Warning || openWrt.Service != "DHCP" ||
            kernel.Time != "+42.025000 с" || kernel.Source != "kernel" || kernel.Service != "USB" ||
            !openWrt.Matches("192.0.2.7", JournalLevel.Warning, "dnsmasq") ||
            openWrt.Matches("", JournalLevel.Info, "DHCP") || openWrt.Matches("", null, "Wi-Fi"))
            return Failed();

        const string keyType = "OPENSSH PRIVATE KEY";
        var secrets = new[] { input, credential, bearer, fragment, path, uuid, wire, query, userInfo };
        var safe = sanitizer.Clean($""" {input} password="{credential}" Authorization: Bearer {bearer} https://{userInfo}@example.com/{path}?key=x#{fragment} custom://{uuid}@example.com key={query} "privateKey":"{wire}" """);
        if (secrets.Any(safe.Contains) ||
            sanitizer.Clean($"-----BEGIN {keyType}-----") != "••••" ||
            sanitizer.Clean("unexpected key material") != "••••" ||
            sanitizer.Clean($"-----END {keyType}-----") != "••••" ||
            sanitizer.Clean("normal message") != "normal message")
            return Failed();

        var history = new JournalHistory(limit: 4);
        var row = JournalEntry.Note("test", "старый");
        history.Add(row, "a");
        history.Add(row, "b");
        history.Add(row, "b");
        history.Recover([(row, "before"), (row, "a"), (row, "b"), (row, "b"), (row, "b")]);
        if (history.Count != 4 || history.Version != 4) return Failed();
        history.Recover([(row, "z")]);
        if (history.Count != 4 || history.Evicted != 2 || history.Snapshot()[2].Source != "logread") return Failed();

        var split = new JournalHistory();
        foreach (var key in new[] { "a", "b", "c", "d" }) split.Add(row, key);
        if (!split.PartialOverlap([(row, "a"), (row, "b")]) ||
            !split.PartialOverlap([(row, "b"), (row, "c")]) ||
            split.PartialOverlap([(row, "b"), (row, "c"), (row, "d")]) ||
            split.PartialOverlap([(row, "unrelated")])) return Failed();

        var bounded = new JournalHistory();
        for (int i = 0; i < 80_000; i++) bounded.Add(row, i.ToString());
        if (bounded.Count != 3000 || bounded.Evicted != 77_000) return Failed();
        using var source = new StringReader("first\r\n" + new string('s', JournalLineReader.Limit + 5) + "\nlast");
        var reader = new JournalLineReader(source);
        string? Read() => reader.Read(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        if (Read() != "first" || Read() != JournalLineReader.Oversized || Read() != "last" || Read() is not null)
            return Failed();

        using var broken = new StringReader("first\ntruncated");
        var stream = new JournalLineReader(broken, requireNewline: true);
        if (stream.Read(default).AsTask().GetAwaiter().GetResult() != "first" ||
            stream.Read(default).AsTask().GetAwaiter().GetResult() != null) return Failed();

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { reader.Read(canceled.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return true; }
        return Failed();
    }

    private static bool CheckRowUpdates()
    {
        var buffer = new JournalHistory(limit: 4);
        var view = new JournalRows();
        var grid = new DataGrid { ItemsSource = view.Items, CanUserAddRows = false, IsReadOnly = true };
        var changes = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)view.Items).CollectionChanged += (_, change) => changes.Add(change);
        var first = new JournalEntry("12:00", JournalLevel.Info, "service", "service", "first");
        var duplicate1 = new JournalEntry("12:01", JournalLevel.Info, "service", "service", "duplicate");
        var duplicate2 = new JournalEntry("12:01", JournalLevel.Info, "service", "service", "duplicate");
        var tail = new JournalEntry("12:02", JournalLevel.Info, "service", "service", "tail");
        var appended = new JournalEntry("12:03", JournalLevel.Info, "service", "service", "appended");
        foreach (var row in new[] { first, duplicate1, duplicate2, tail }) buffer.Add(row);

        var paused = buffer.Snapshot();
        view.Apply(paused);
        grid.SelectedItems.Add(first);
        grid.SelectedItems.Add(duplicate1);
        grid.SelectedItems.Add(duplicate2);
        changes.Clear();
        if (view.Apply(buffer.Snapshot()).Changed || changes.Count != 0 ||
            !ReferenceEquals(view.Items[1], duplicate1) || !ReferenceEquals(view.Items[2], duplicate2))
            return Failed();

        buffer.Add(appended);
        // A paused view still updates against the frozen snapshot.
        if (view.Apply(paused, topIndex: 2).Changed || changes.Count != 0) return Failed();
        var resumed = view.Apply(buffer.Snapshot(), topIndex: 2);
        if (!resumed.Changed || resumed.ScrollIndex != 1 || changes.Count != 2 ||
            changes[0].Action != NotifyCollectionChangedAction.Remove || changes[0].OldItems?[0] != first ||
            changes[1].Action != NotifyCollectionChangedAction.Add || changes[1].NewItems?[0] != appended ||
            grid.SelectedItems.Count != 2 || !grid.SelectedItems.Contains(duplicate1) || !grid.SelectedItems.Contains(duplicate2) ||
            !ReferenceEquals(view.Items[0], duplicate1) || !ReferenceEquals(view.Items[1], duplicate2))
            return Failed();

        var filtered = buffer.Snapshot().Where(row => row.Matches("duplicate", null, "")).ToArray();
        changes.Clear();
        if (view.Apply(filtered, topIndex: 1).ScrollIndex != 1 ||
            changes.Count != 2 || changes.Any(change => change.Action != NotifyCollectionChangedAction.Remove))
            return Failed();
        changes.Clear();
        if (view.Apply(filtered.ToArray(), topIndex: 1).Changed || changes.Count != 0) return Failed();
        if (view.Apply(buffer.Snapshot(), topIndex: 1).ScrollIndex != 1) return Failed();

        buffer.Add(new JournalEntry("12:04", JournalLevel.Info, "service", "service", "tail"));
        changes.Clear();
        if (view.Apply(buffer.Snapshot(), topIndex: 0).ScrollIndex != 0 ||
            changes.Count != 2 || changes[0].OldItems?[0] != duplicate1 ||
            grid.SelectedItems.Count != 1 || !grid.SelectedItems.Contains(duplicate2) ||
            !ReferenceEquals(view.Items[0], duplicate2))
            return Failed();

        changes.Clear();
        view.Apply([]);
        return view.Items.Count == 0 && grid.SelectedItems.Count == 0 && changes.Count == 4 &&
            changes.All(change => change.Action == NotifyCollectionChangedAction.Remove);
    }
}
