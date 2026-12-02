using System.Globalization;

namespace Vakage.Core.Library;

/// <summary>Which files a list shows, by their standing (the person's mark, else Vakage's suggestion).</summary>
public enum FileList
{
    All,
    Important,
    Irrelevant,
    Unsorted,
    /// <summary>PDFs and other documents, and pictures whose text reads as a document.</summary>
    Documents,
}

/// <summary>How a list of files is ordered; the most recent first unless asked otherwise, as everywhere in Tekhnexos.</summary>
public enum FileOrder
{
    Recent,
    Largest,
    Smallest,
    Oldest,
}

/// <summary>What the messages and the file itself say about a file: what the suggestion rules weigh.</summary>
public sealed record FileFacts(
    string Media,
    int Chats = 1,
    bool Channel = false,
    bool Forwarded = false,
    bool OwnFromMe = false,
    bool AllPerson = false,
    bool CloseChat = false,
    double Shape = 0,
    int LongSide = 0,
    bool NoisyFromOthers = false,
    int? OcrWords = null,
    string? DocKind = null,
    double AgeYears = 0,
    int ForwardScore = 0)
{
    /// <summary>The proportions a phone camera takes (4:3, 16:9) at a camera's size, not a meme's.</summary>
    public bool CameraLike => Media == "image" && LongSide >= 1000 && (Shape is >= 1.30 and <= 1.36 || Shape is >= 1.74 and <= 1.80);
}

public sealed record SuggestionResult(int Important, int Irrelevant, int Unsorted);

public sealed record ReduceResult(int ToText, int ToThumbnail, int Removed, int Kept, long BytesFreed, IReadOnlyList<string> Notes);

/// <summary>One page of a file list, and how many files the filter matches in all.</summary>
public sealed record FilePage(IReadOnlyList<StoredFile> Files, int Total);

/// <summary>One time a stored file was sent. Most recent first when listed.</summary>
public sealed record FileUse(long MessageId, long ChatId, string ChatTitle, DateTime SentAt, string? Sender);

/// <summary>
/// The messages around one send of a file, and the messages that quote it.
/// <paramref name="Before"/> and <paramref name="After"/> are in conversation
/// order (oldest first), at most ten each. <paramref name="Replies"/> is every
/// message in that same chat whose reply points at this one, most recent first.
/// </summary>
public sealed record MediaContext(
    StoredMessage Message,
    string ChatTitle,
    IReadOnlyList<StoredMessage> Before,
    IReadOnlyList<StoredMessage> After,
    IReadOnlyList<StoredMessage> Replies);

/// <summary>How many files share one standing, in the words the Files screen shows.</summary>
public sealed record StandingBucket(string Label, int Count);

/// <summary>A file a bulk action can mark or reduce, without loading the rest of its row.</summary>
public readonly record struct FileRef(long Id, long Size, bool Reduced);

/// <summary>
/// Sorting the files of an archive into what is precious and what is noise,
/// and letting the noise go. Every file stands on one of three lists:
/// important, irrelevant, or unsorted. Vakage suggests a standing from what
/// it knows (forwarded, a sticker, sent around many chats, an own photo in a
/// close one-to-one chat); the person's own mark always wins, and a
/// suggestion never overrides it. Reducing an irrelevant file keeps its text
/// (an image that is only words, a PDF) or a small thumbnail, and deletes the
/// original; a file marked important is never reduced and never deleted.
/// </summary>
public sealed partial class ArchiveLibrary
{
    public const string Important = "important";
    public const string Irrelevant = "irrelevant";

    /// <summary>How many messages each side of a file the context view shows.</summary>
    public const int ContextRadius = 10;

    /// <summary>
    /// The words a file's standing is shown as. A mark wins outright; a suggestion
    /// keeps its question mark and its reason, so two files Vakage described the
    /// same way share one label.
    /// </summary>
    public static string StandingLabel(string? mark, string? suggestion, string? reason, string? reduced)
    {
        var standing = mark is not null ? mark
            : suggestion is not null ? $"{suggestion}? ({reason})"
            : reason is not null ? $"unsorted ({reason})" : "unsorted";
        return reduced is not null ? $"{standing}, now {reduced}" : standing;
    }

    /// <summary>The same words as <see cref="StandingLabel"/>, for a SQL filter.</summary>
    private const string StandingSql =
        "(CASE WHEN f.mark IS NOT NULL THEN f.mark " +
        "WHEN f.suggestion IS NOT NULL THEN f.suggestion || '? (' || ifnull(f.suggestion_reason, '') || ')' " +
        "WHEN f.suggestion_reason IS NOT NULL THEN 'unsorted (' || f.suggestion_reason || ')' " +
        "ELSE 'unsorted' END " +
        "|| CASE WHEN f.reduced IS NOT NULL THEN ', now ' || f.reduced ELSE '' END)";

    /// <summary>A person chat counts as close from this many messages on.</summary>
    public const int CloseChatMessages = 100;

    /// <summary>A picture with this many words or more is kept as its text alone.</summary>
    public const int TextPictureWords = 20;

    public string ThumbsRoot => Path.Combine(Root, "thumbs");

    /// <summary>Long side over short side from which a picture is taken for a screenshot.</summary>
    public const double ScreenshotShape = 1.9;

    /// <summary>Reads the size of every picture not measured yet, from its header alone.</summary>
    private void MeasurePictures()
    {
        using var conn = Connect();
        var pending = Query(conn, """
            SELECT f.id, f.sha256, f.ext FROM files f
            WHERE f.width IS NULL AND f.reduced IS NULL AND f.ext IN ('.jpg', '.jpeg', '.png', '.webp', '.gif', '.bmp')
            """, r => (Id: r.GetInt64(0), Sha: r.GetString(1), Ext: r.GetString(2)));
        if (pending.Count == 0) return;
        using var tx = conn.BeginTransaction();
        foreach (var p in pending)
        {
            var (w, h) = (0, 0);
            try
            {
                using var codec = SkiaSharp.SKCodec.Create(StorePath(p.Sha, p.Ext));
                if (codec is not null) (w, h) = (codec.Info.Width, codec.Info.Height);
            }
            catch (Exception)
            {
                // Unreadable: measured as 0 x 0, so it is not tried again.
            }
            Exec(conn, "UPDATE files SET width = $w, height = $h WHERE id = $f", ("$w", w), ("$h", h), ("$f", p.Id));
        }
        tx.Commit();
    }

    /// <summary>
    /// Every file of an account, largest first unless <paramref name="order"/> says otherwise.
    /// With a sender, only the files that person sent (<paramref name="excludeSender"/> turns that around);
    /// <paramref name="list"/> keeps one of the broad lists, and <paramref name="standing"/> keeps one
    /// exact label (a mark, or a suggestion with its reason).
    /// </summary>
    public IReadOnlyList<StoredFile> Files(long accountId, string? sender = null, bool excludeSender = false, FileList list = FileList.All,
        IReadOnlyList<long>? chatIds = null, IReadOnlyList<string>? mediaTypes = null, FileOrder order = FileOrder.Largest, string? standing = null)
        => QueryFiles(accountId, sender, excludeSender, list, chatIds, mediaTypes, order, standing).Files;

    /// <summary>
    /// One page of <see cref="Files"/>. <paramref name="take"/> null returns the whole filter;
    /// the total is how many match, whether or not they are on this page.
    /// </summary>
    public FilePage QueryFiles(long accountId, string? sender = null, bool excludeSender = false, FileList list = FileList.All,
        IReadOnlyList<long>? chatIds = null, IReadOnlyList<string>? mediaTypes = null, FileOrder order = FileOrder.Largest,
        string? standing = null, int skip = 0, int? take = null)
    {
        if (skip < 0) skip = 0;
        var (filter, bound) = FileFilterSql(accountId, sender, excludeSender, list, chatIds, mediaTypes, standing);
        var parameters = bound.ToList();
        var limit = "";
        if (take is not null || skip > 0)
        {
            limit = " LIMIT $take OFFSET $skip";
            parameters.Add(("$take", (object)(take ?? -1)));
            parameters.Add(("$skip", skip));
        }
        using var conn = Connect();
        var files = Query(conn, $"""
            SELECT f.id, f.sha256, f.size, f.name, f.ext,
                   group_concat(DISTINCT ifnull(m.sender, '')), group_concat(DISTINCT c.title), min(coalesce(m.sent_utc, m.sent_at)), count(m.id),
                   ifnull(max(m.media_type), 'document'), f.mark, f.suggestion, f.suggestion_reason, f.reduced, f.thumb, f.text
            FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id
            WHERE c.account_id = $a {filter}
            GROUP BY f.id ORDER BY {order switch
            {
                FileOrder.Recent => "max(coalesce(m.sent_utc, m.sent_at)) DESC",
                FileOrder.Oldest => "min(coalesce(m.sent_utc, m.sent_at))",
                FileOrder.Smallest => "f.size",
                _ => "f.size DESC",
            }}, f.id{limit}
            """,
            MapFile, parameters.ToArray());
        if (take is null && skip == 0) return new FilePage(files, files.Count);
        var total = (int)Scalar(conn, $"""
            SELECT count(*) FROM (
              SELECT f.id FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id
              WHERE c.account_id = $a {filter} GROUP BY f.id)
            """, parameters.Where(p => p.Name is not ("$take" or "$skip")).ToArray());
        return new FilePage(files, total);
    }

    /// <summary>
    /// The distinct standings among the files that already match the other filters,
    /// each with how many files wear it. Alphabetical, so the same suggestion sits together.
    /// </summary>
    public IReadOnlyList<StandingBucket> FileStandings(long accountId, string? sender = null, bool excludeSender = false, FileList list = FileList.All,
        IReadOnlyList<long>? chatIds = null, IReadOnlyList<string>? mediaTypes = null)
    {
        var (filter, parameters) = FileFilterSql(accountId, sender, excludeSender, list, chatIds, mediaTypes, standing: null);
        using var conn = Connect();
        return Query(conn, $"""
            SELECT {StandingSql} AS standing, count(DISTINCT f.id)
            FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id
            WHERE c.account_id = $a {filter}
            GROUP BY standing ORDER BY standing COLLATE NOCASE
            """,
            r => new StandingBucket(r.GetString(0), r.GetInt32(1)), parameters);
    }

    /// <summary>The ids of every file matching the filter, for a mark or a reduction that covers every page.</summary>
    public IReadOnlyList<FileRef> FileRefs(long accountId, string? sender = null, bool excludeSender = false, FileList list = FileList.All,
        IReadOnlyList<long>? chatIds = null, IReadOnlyList<string>? mediaTypes = null, string? standing = null)
    {
        var (filter, parameters) = FileFilterSql(accountId, sender, excludeSender, list, chatIds, mediaTypes, standing);
        using var conn = Connect();
        return Query(conn, $"""
            SELECT f.id, f.size, f.reduced IS NOT NULL
            FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id
            WHERE c.account_id = $a {filter}
            GROUP BY f.id
            """,
            r => new FileRef(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2) == 1), parameters);
    }

    /// <summary>The shared WHERE of the file lists. Chat ids are numbers; media types are a closed set, quotes stripped.</summary>
    private static (string Filter, (string Name, object Value)[] Parameters) FileFilterSql(long accountId, string? sender, bool excludeSender,
        FileList list, IReadOnlyList<long>? chatIds, IReadOnlyList<string>? mediaTypes, string? standing)
    {
        // With a chat chosen, "sent by" is who sent the file in that chat. The same
        // photo sent by someone else in another chat does not count.
        var senderChats = sender is not null && chatIds is { Count: > 0 } ? $" AND m2.chat_id IN ({IdList(chatIds)})" : "";
        var filter = sender is null ? "" : excludeSender
            ? $" AND f.id NOT IN (SELECT m2.file_id FROM messages m2 JOIN chats c2 ON c2.id = m2.chat_id WHERE c2.account_id = $a AND m2.sender = $s AND m2.file_id IS NOT NULL{senderChats})"
            : $" AND f.id IN (SELECT m2.file_id FROM messages m2 JOIN chats c2 ON c2.id = m2.chat_id WHERE c2.account_id = $a AND m2.sender = $s AND m2.file_id IS NOT NULL{senderChats})";
        filter += list switch
        {
            FileList.Documents => " AND (f.doc_kind IS NOT NULL AND f.doc_kind <> 'text' OR f.ext IN ('.pdf', '.doc', '.docx', '.xls', '.xlsx', '.ppt', '.pptx', '.odt', '.txt', '.rtf'))",
            FileList.Important => " AND coalesce(f.mark, f.suggestion) = 'important'",
            FileList.Irrelevant => " AND coalesce(f.mark, f.suggestion) = 'irrelevant'",
            FileList.Unsorted => " AND coalesce(f.mark, f.suggestion) IS NULL",
            _ => "",
        };
        // Exchanged with one person (all their chat histories) or in one group, and of some kinds.
        if (chatIds is { Count: > 0 })
            filter += $" AND f.id IN (SELECT m3.file_id FROM messages m3 WHERE m3.chat_id IN ({string.Join(",", chatIds)}) AND m3.file_id IS NOT NULL)";
        if (mediaTypes is { Count: > 0 })
            filter += $" AND f.id IN (SELECT m4.file_id FROM messages m4 WHERE m4.media_type IN ({string.Join(",", mediaTypes.Select(t => "'" + t.Replace("'", "", StringComparison.Ordinal) + "'"))}) AND m4.file_id IS NOT NULL)";
        var parameters = new List<(string, object)> { ("$a", accountId) };
        if (sender is not null) parameters.Add(("$s", sender));
        if (standing is not null)
        {
            filter += $" AND {StandingSql} = $standing";
            parameters.Add(("$standing", standing));
        }
        return (filter, parameters.ToArray());
    }

    private StoredFile MapFile(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), StorePath(r.GetString(1), r.GetString(4)),
        (r.IsDBNull(5) ? "" : r.GetString(5)).Replace(",", ", "), (r.IsDBNull(6) ? "" : r.GetString(6)).Replace(",", ", "),
        DateTime.ParseExact(r.GetString(7), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), r.GetInt32(8),
        r.GetString(9), Str(r, 10), Str(r, 11), Str(r, 12), Str(r, 13),
        Str(r, 14) is { } thumb ? Path.Combine(Root, thumb) : null, Str(r, 15));

    private static string? Str(Microsoft.Data.Sqlite.SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    /// <summary>The person's decision: important, irrelevant, or null to leave it to the suggestion.</summary>
    public void Mark(IReadOnlyList<long> fileIds, string? mark)
    {
        if (mark is not (null or Important or Irrelevant)) throw new ArgumentException("A mark is important, irrelevant or none.", nameof(mark));
        using var conn = Connect();
        using var tx = conn.BeginTransaction();
        foreach (var id in fileIds)
            Exec(conn, "UPDATE files SET mark = $m WHERE id = $f", ("$m", (object?)mark ?? DBNull.Value), ("$f", id));
        tx.Commit();
    }

    /// <summary>
    /// Works out a suggested standing for every file from what the messages
    /// carrying it say. Run after every import; it never touches a mark.
    /// </summary>
    public SuggestionResult Suggest()
    {
        MeasurePictures();
        using var conn = Connect();
        var rows = Query(conn, $"""
            WITH sizes AS (SELECT chat_id, count(*) AS n FROM messages GROUP BY chat_id)
            SELECT f.id,
                   ifnull(max(m.media_type), 'document'),
                   count(DISTINCT m.chat_id),
                   max(ifnull(c.kind, '') = 'channel'),
                   max(m.forwarded),
                   min(m.forwarded),
                   max(m.sender_key = 'me' AND m.forwarded = 0),
                   min(ifnull(c.kind, 'person') = 'person'),
                   max(ifnull(c.kind, 'person') = 'person' AND s.n >= {CloseChatMessages}),
                   f.width, f.height,
                   max(c.noisy = 1 AND ifnull(m.sender_key, '') <> 'me'), f.ocr_words, f.doc_kind,
                   min(coalesce(m.sent_utc, m.sent_at)), max(ifnull(m.forward_score, 0))
            FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id JOIN sizes s ON s.chat_id = m.chat_id
            GROUP BY f.id
            """,
            r =>
            {
                long w = r.IsDBNull(9) ? 0 : r.GetInt64(9), h = r.IsDBNull(10) ? 0 : r.GetInt64(10);
                var first = DateTime.ParseExact(r.GetString(14), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                return (Id: r.GetInt64(0), Facts: new FileFacts(
                    Media: r.GetString(1),
                    Chats: r.GetInt32(2),
                    Channel: r.GetInt64(3) == 1,
                    Forwarded: r.GetInt64(5) == 1,
                    OwnFromMe: !r.IsDBNull(6) && r.GetInt64(6) == 1,
                    AllPerson: r.GetInt64(7) == 1,
                    CloseChat: r.GetInt64(8) == 1,
                    Shape: w == 0 || h == 0 ? 0 : (double)Math.Max(w, h) / Math.Min(w, h),
                    LongSide: (int)Math.Max(w, h),
                    NoisyFromOthers: !r.IsDBNull(11) && r.GetInt64(11) == 1,
                    OcrWords: r.IsDBNull(12) ? null : r.GetInt32(12),
                    DocKind: r.IsDBNull(13) ? null : r.GetString(13),
                    AgeYears: (DateTime.UtcNow - first).TotalDays / 365.25,
                    ForwardScore: r.GetInt32(15)));
            });

        int important = 0, irrelevant = 0, unsorted = 0;
        using var tx = conn.BeginTransaction();
        foreach (var f in rows)
        {
            var (standing, reason) = SuggestFor(f.Facts);
            Exec(conn, "UPDATE files SET suggestion = $s, suggestion_reason = $r WHERE id = $f",
                ("$s", (object?)standing ?? DBNull.Value), ("$r", (object?)reason ?? DBNull.Value), ("$f", f.Id));
            if (standing == Important) important++;
            else if (standing == Irrelevant) irrelevant++;
            else unsorted++;
        }
        tx.Commit();
        return new SuggestionResult(important, irrelevant, unsorted);
    }

    /// <summary>A shorthand for tests and callers with only a few facts.</summary>
    internal static (string? Standing, string? Reason) SuggestFor(string media, int chats, bool channel, bool forwarded,
        bool ownFromMe, bool allPerson, bool closeChat, double shape = 0)
        => SuggestFor(new FileFacts(media, chats, channel, forwarded, ownFromMe, allPerson, closeChat, shape));

    /// <summary>The rules, in order; the first that applies decides. Explainable on purpose.</summary>
    public static (string? Standing, string? Reason) SuggestFor(FileFacts f)
    {
        var visual = f.Media is "image" or "video";
        if (f.Media == "sticker") return (Irrelevant, "a sticker");
        if (f.Media == "gif") return (Irrelevant, "a GIF");
        if (f.Channel) return (Irrelevant, "from a channel");
        if ((visual || f.Media == "audio") && f.Forwarded)
            return (Irrelevant, f.ForwardScore >= 5 ? "forwarded many times" : "forwarded: someone else's, passed along");

        // Documents, from the words read in them (a PDF, or a photo of a paper).
        if (f.DocKind is { } kind && kind != Documents.Text && (f.Media == "document" || f.Media == "image"))
        {
            var what = Documents.Describe(kind);
            var year = DateTime.UtcNow.AddDays(-f.AgeYears * 365.25).Year;
            switch (kind)
            {
                case Documents.Receipt or Documents.Bill when f.AgeYears >= 1:
                    return (Irrelevant, $"{what} from {year}: its text is enough");
                case Documents.Ticket when f.AgeYears >= 1:
                    return (Irrelevant, $"{what} from {year}: its text is enough");
                case Documents.Receipt or Documents.Bill or Documents.Ticket:
                    return (null, $"{what}, still recent");
                default:
                    return (Important, what);
            }
        }
        if (f.Media == "image" && f.OcrWords >= TextPictureWords && f.NoisyFromOthers)
            return (Irrelevant, "a picture of words, in a noisy chat");

        if (visual && f.Chats >= 3) return (Irrelevant, $"sent around {f.Chats} chats");

        // A noisy chat (a relative's daily forwards): pruned hard, but a real
        // photo, of the camera's shape and without words, may be the family's.
        if (f.NoisyFromOthers)
        {
            if (f.Media == "audio") return (Important, "a voice note");
            if (f.Media == "video") return (null, "a video in a noisy chat: worth a look");
            if (f.Media == "image")
                return f.CameraLike && (f.OcrWords ?? 0) < 5
                    ? (Important, "looks like a camera photo, in a noisy chat")
                    : (Irrelevant, f.OcrWords > 0 ? "a picture with words, in a noisy chat" : "everyday noise, in a noisy chat");
        }

        // A camera takes 4:3 or 16:9; a phone's screen is about 9:19.5. A
        // screenshot is rarely precious and rarely junk: left for the person.
        if (f.Media == "image" && f.Shape >= ScreenshotShape) return (null, "shaped like a screenshot");
        if (f.Media == "image" && f.OcrWords >= TextPictureWords) return (null, "a picture of words");
        if (visual && f.OwnFromMe) return (Important, f.Media == "video" ? "a video of your own" : "a photo of your own");
        if (f.AllPerson && f.CloseChat)
        {
            if (f.Media == "audio") return (Important, "a voice note in a close one-to-one chat");
            if (visual) return (Important, f.Media == "video" ? "a video sent in a close one-to-one chat" : "a photo sent in a close one-to-one chat");
        }
        if (f.Media == "document") return (null, "a document");
        return (null, null);
    }

    /// <summary>Marks chats as noisy (a relative's daily forwards): their files are pruned hard.</summary>
    public void SetNoisy(IReadOnlyList<long> chatIds, bool noisy)
    {
        using var conn = Connect();
        foreach (var id in chatIds)
            Exec(conn, "UPDATE chats SET noisy = $n WHERE id = $c", ("$n", noisy ? 1 : 0), ("$c", id));
    }

    /// <summary>
    /// Reads the words in the account's pictures and PDFs that have not been
    /// read yet, several at a time, and keeps them with each file with the kind
    /// of document they make. Nothing is deleted. Returns how many were read.
    /// </summary>
    public int ReadTexts(long accountId, IReadOnlyList<long>? chatIds, ITextReader reader, int jobs = 6, Action<string>? progress = null,
        CancellationToken cancel = default)
    {
        if (reader.Unavailable is { } why) throw new InvalidOperationException(why);
        List<(long Id, string Path)> pending;
        using (var conn = Connect())
        {
            var chatFilter = chatIds is { Count: > 0 } ? $"AND m.chat_id IN ({string.Join(",", chatIds)})" : "";
            pending = Query(conn, $"""
                SELECT DISTINCT f.id, f.sha256, f.ext FROM files f JOIN messages m ON m.file_id = f.id JOIN chats c ON c.id = m.chat_id
                WHERE c.account_id = $a {chatFilter} AND f.ocr IS NULL AND f.reduced IS NULL
                  AND (f.ext = '.pdf' OR (f.ext IN ('.jpg', '.jpeg', '.png') AND ifnull(m.media_type, 'image') = 'image'))
                """, r => (r.GetInt64(0), StorePath(r.GetString(1), r.GetString(2))), ("$a", accountId));
        }
        var results = new System.Collections.Concurrent.ConcurrentQueue<(long Id, string Text)>();
        var done = 0;
        void Flush()
        {
            if (results.IsEmpty) return;
            using var conn = Connect();
            using var tx = conn.BeginTransaction();
            while (results.TryDequeue(out var r))
                Exec(conn, "UPDATE files SET ocr = $t, ocr_words = $w, doc_kind = $k WHERE id = $f",
                    ("$t", r.Text), ("$w", Thumbnails.Words(r.Text)), ("$k", (object?)Documents.Classify(r.Text) ?? DBNull.Value), ("$f", r.Id));
            tx.Commit();
        }
        Parallel.ForEach(pending, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, jobs), CancellationToken = cancel }, p =>
        {
            if (!File.Exists(p.Path)) return;
            var text = reader.Read(p.Path);
            if (text is null) return; // unreadable now: tried again next time
            results.Enqueue((p.Id, text));
            var n = Interlocked.Increment(ref done);
            if (n % 100 == 0)
            {
                lock (results) Flush();
                progress?.Invoke($"{n:N0}/{pending.Count:N0} read");
            }
        });
        lock (results) Flush();
        return done;
    }

    /// <summary>
    /// Ties together the account's one-to-one chats saved under one name with
    /// different numbers ("Ana (+5511…)", "Ana (+24499…)"): the same person,
    /// each history kept apart, readable alone or all together. A chat already
    /// tied to others brings its group along. Returns the groups made or grown.
    /// </summary>
    public int GroupSameNames(long accountId)
    {
        var chats = Chats(accountId).Where(c => (c.Kind ?? "person") == "person").ToList();
        var groups = 0;
        foreach (var family in chats.Where(c => c.Title.Contains(" (+")).GroupBy(c => c.Title[..c.Title.IndexOf(" (+", StringComparison.Ordinal)]))
        {
            var members = family.ToList();
            if (members.Count < 2 || members.Select(m => m.ThreadId).Distinct().Count() == 1 && members[0].ThreadId is not null) continue;
            Join(members.Select(m => m.Id).ToList(), family.Key);
            groups++;
        }
        return groups;
    }

    /// <summary>
    /// Lets irrelevant files go. Of each one only what matters is kept: the
    /// words of a picture that is mostly text, or of a PDF; a small thumbnail of
    /// any other picture or video; nothing but a notice for the rest. The
    /// original is then deleted from the store. A file marked important, or not
    /// standing as irrelevant, is left alone, as is anything that could not be
    /// read or thumbnailed safely. With <paramref name="fileIds"/> null, every
    /// irrelevant file of the account.
    /// </summary>
    public ReduceResult Reduce(long accountId, IReadOnlyList<long>? fileIds, ITextReader? reader, Action<string>? progress = null, bool chosen = false)
    {
        // Files the person picked themselves are compressed whatever their
        // standing; otherwise only irrelevant ones. Important ones never.
        var candidates = Files(accountId, list: chosen ? FileList.All : FileList.Irrelevant)
            .Where(f => f.Reduced is null && f.Mark != Important && (fileIds is null || fileIds.Contains(f.Id)))
            .ToList();
        int toText = 0, toThumb = 0, removed = 0, kept = 0, n = 0;
        long freed = 0;
        var notes = new List<string>();
        var canRead = reader is not null && reader.Unavailable is null;

        foreach (var f in candidates)
        {
            progress?.Invoke($"{++n}/{candidates.Count}  {f.Name}");
            if (!File.Exists(f.Path))
            {
                kept++;
                continue;
            }
            var ext = Path.GetExtension(f.Path).ToLowerInvariant();
            string? reduced = null, thumb = null, text = null;

            if (f.MediaType is "image" or "sticker" or "gif")
            {
                var words = canRead && f.MediaType == "image" ? reader!.Read(f.Path) : null;
                if (words is not null && Thumbnails.Words(words) >= TextPictureWords)
                {
                    reduced = "text";
                    text = words;
                }
                else if (Thumbnails.FromImage(f.Path, ThumbPathFor(f.Sha256)))
                {
                    reduced = "thumbnail";
                    thumb = ThumbRelative(f.Sha256);
                    text = words is { Length: > 0 } ? words : null;
                }
            }
            else if (f.MediaType == "video")
            {
                if (Thumbnails.FromVideo(f.Path, ThumbPathFor(f.Sha256)))
                {
                    reduced = "thumbnail";
                    thumb = ThumbRelative(f.Sha256);
                }
                else
                {
                    reduced = "removed";
                }
            }
            else if (ext == ".pdf")
            {
                var words = canRead ? reader!.Read(f.Path) : null;
                words = string.IsNullOrWhiteSpace(words) ? null : words;
                if (words is not null && words.Count(char.IsLetter) >= 80)
                {
                    reduced = "text";
                    text = words;
                }
            }
            else if (f.MediaType == "audio")
            {
                reduced = "removed";
            }

            if (reduced is null)
            {
                kept++;
                notes.Add($"Kept {f.Name}: nothing safe to keep in its place.");
                continue;
            }

            using (var conn = Connect())
                Exec(conn, "UPDATE files SET reduced = $r, thumb = $t, text = $x, reduced_at = $n WHERE id = $f",
                    ("$r", reduced), ("$t", (object?)thumb ?? DBNull.Value), ("$x", (object?)text ?? DBNull.Value), ("$n", Now()), ("$f", f.Id));
            try
            {
                File.Delete(f.Path);
                freed += f.Size;
            }
            catch (IOException ex)
            {
                notes.Add($"{f.Name} is marked reduced, but its original could not be deleted yet: {ex.Message}");
            }

            switch (reduced)
            {
                case "text": toText++; break;
                case "thumbnail": toThumb++; break;
                default: removed++; break;
            }
        }
        if (reader?.Unavailable is { } why) notes.Insert(0, why);
        return new ReduceResult(toText, toThumb, removed, kept, freed, notes);
    }

    /// <summary>
    /// Deletes messages for good: they leave the archive, a later import of
    /// the same phone does not bring them back, and a file goes with them
    /// when nothing else uses it (never one marked important). Returns the bytes freed.
    /// </summary>
    public long DeleteMessages(IReadOnlyList<long> messageIds)
    {
        if (messageIds.Count == 0) return 0;
        using var conn = Connect();
        using (var tx = conn.BeginTransaction())
        {
            var ids = string.Join(",", messageIds);
            Exec(conn, $"INSERT OR IGNORE INTO excluded_messages (chat_id, source_id) SELECT chat_id, source_id FROM messages WHERE id IN ({ids}) AND source_id IS NOT NULL");
            Exec(conn, $"DELETE FROM messages WHERE id IN ({ids})");
            tx.Commit();
        }
        return DeleteOrphanFiles(conn);
    }

    /// <summary>
    /// Keeps the messages but lets their files go: where each was, a notice
    /// says the media was deleted. A file another message still uses stays
    /// for that one. Returns the bytes freed.
    /// </summary>
    public long DeleteMedia(IReadOnlyList<long> messageIds)
    {
        if (messageIds.Count == 0) return 0;
        using var conn = Connect();
        Exec(conn, $"UPDATE messages SET file_id = NULL, media_deleted = 1, thumb = NULL WHERE id IN ({string.Join(",", messageIds)}) AND (file_id IS NOT NULL OR thumb IS NOT NULL)");
        return DeleteOrphanFiles(conn);
    }

    /// <summary>The files of these messages, for compressing or marking them.</summary>
    public IReadOnlyList<long> FilesOf(IReadOnlyList<long> messageIds)
    {
        if (messageIds.Count == 0) return [];
        using var conn = Connect();
        return Query(conn, $"SELECT DISTINCT file_id FROM messages WHERE id IN ({string.Join(",", messageIds)}) AND file_id IS NOT NULL", r => r.GetInt64(0));
    }

    /// <summary>Removes stored files no message uses any more, except those marked important.</summary>
    private long DeleteOrphanFiles(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        List<(long Id, string Sha, string Ext, long Size, string? Reduced)> orphans;
        using (var tx = conn.BeginTransaction())
        {
            orphans = Query(conn, "SELECT f.id, f.sha256, f.ext, f.size, f.reduced FROM files f WHERE ifnull(f.mark, '') <> 'important' AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.file_id = f.id)",
                r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4))).ToList();
            foreach (var o in orphans) Exec(conn, "DELETE FROM files WHERE id = $f", ("$f", o.Id));
            tx.Commit();
        }
        long freed = 0;
        foreach (var o in orphans)
        {
            foreach (var path in new[] { StorePath(o.Sha, o.Ext), ThumbPathFor(o.Sha), VideoPreviewPath(o.Sha) })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var size = new FileInfo(path).Length;
                    File.Delete(path);
                    freed += size;
                }
                catch (IOException)
                {
                    // Left behind; harmless.
                }
            }
        }
        return freed;
    }

    private static readonly object PreviewGate = new();

    /// <summary>A small picture from the middle of a video, made once and kept under thumbs\v.</summary>
    public string? VideoPreview(string sha256, string path)
    {
        var target = VideoPreviewPath(sha256);
        if (File.Exists(target)) return target;
        lock (PreviewGate)
        {
            if (File.Exists(target)) return target;
            return File.Exists(path) && Thumbnails.FromVideo(path, target, maxSide: 420) ? target : null;
        }
    }

    private string VideoPreviewPath(string sha256) => Path.Combine(Root, "thumbs", "v", sha256[..2], sha256 + ".jpg");

    /// <summary>Reads a file's text and keeps it beside the file, which stays (a PDF worth searching, say).</summary>
    public string? ExtractText(long fileId, ITextReader reader)
    {
        using var conn = Connect();
        var row = Query(conn, "SELECT sha256, ext FROM files WHERE id = $f AND reduced IS NULL", r => (r.GetString(0), r.GetString(1)), ("$f", fileId));
        if (row.Count == 0) return null;
        var text = reader.Read(StorePath(row[0].Item1, row[0].Item2));
        if (text is not null)
            Exec(conn, "UPDATE files SET text = $x WHERE id = $f", ("$x", text), ("$f", fileId));
        return text;
    }

    /// <summary>
    /// Each time <paramref name="fileId"/> was sent in this account, most recent
    /// first. <paramref name="chatIds"/> limits that to one conversation (the
    /// Files filter); an empty list is the whole account. Another account's
    /// messages are never included.
    /// </summary>
    public IReadOnlyList<FileUse> FileUses(long accountId, long fileId, IReadOnlyList<long> chatIds)
    {
        using var conn = Connect();
        var chats = chatIds.Count == 0 ? "" : $" AND m.chat_id IN ({IdList(chatIds)})";
        return Query(conn, $"""
            SELECT m.id, m.chat_id, c.title, m.sent_at, m.sent_utc, m.sender
            FROM messages m JOIN chats c ON c.id = m.chat_id
            WHERE m.file_id = $f AND c.account_id = $a {chats}
            ORDER BY coalesce(m.sent_utc, m.sent_at) DESC, m.chat_id DESC, m.seq DESC
            """,
            r => new FileUse(r.GetInt64(0), r.GetInt64(1), r.GetString(2),
                r.IsDBNull(4) ? Parse(r.GetString(3)) : ShownTime(r.GetString(4)),
                r.IsDBNull(5) ? null : r.GetString(5)),
            ("$f", fileId), ("$a", accountId));
    }

    /// <summary>
    /// The ten messages before and after <paramref name="messageId"/>, and every
    /// message in its chat that replies to it. <paramref name="streamChatIds"/>
    /// is the conversation on screen (a joined person's histories, read as one
    /// stream); when it does not contain this message, or mixes in another
    /// account, the window stays inside this message's own chat. Accounts never mix.
    /// </summary>
    public MediaContext? MediaContextOf(long messageId, IReadOnlyList<long> streamChatIds, int radius = ContextRadius)
    {
        if (radius < 0) radius = 0;
        if (radius > 50) radius = 50;
        using var conn = Connect();
        var anchor = Query(conn, """
            SELECT m.chat_id, c.account_id, c.title, m.source_id
            FROM messages m JOIN chats c ON c.id = m.chat_id
            WHERE m.id = $id
            """,
            r => (ChatId: r.GetInt64(0), AccountId: r.GetInt64(1), Title: r.GetString(2), SourceId: r.IsDBNull(3) ? null : r.GetString(3)),
            ("$id", messageId));
        if (anchor.Count == 0) return null;
        var (chatId, accountId, title, sourceId) = anchor[0];

        List<long> stream;
        if (streamChatIds.Count > 0 && streamChatIds.Contains(chatId))
        {
            stream = Query(conn, $"SELECT id FROM chats WHERE account_id = $a AND id IN ({IdList(streamChatIds)})", r => r.GetInt64(0), ("$a", accountId));
            if (!stream.Contains(chatId)) stream = [chatId];
        }
        else
        {
            stream = [chatId];
        }

        var around = Query(conn, $"""
            WITH stream AS (
              SELECT m.id, row_number() OVER (ORDER BY coalesce(m.sent_utc, m.sent_at), m.chat_id, m.seq) AS n
              FROM messages m WHERE m.chat_id IN ({IdList(stream)})
            )
            SELECT id FROM stream
            WHERE n BETWEEN (SELECT n FROM stream WHERE id = $id) - $r AND (SELECT n FROM stream WHERE id = $id) + $r
            ORDER BY n
            """, r => r.GetInt64(0), ("$id", messageId), ("$r", radius));
        if (around.Count == 0) around = [messageId];

        var stanza = StanzaId(sourceId);
        var replies = stanza is null
            ? []
            : Query(conn, """
                SELECT m.id FROM messages m
                WHERE m.chat_id = $c AND m.reply_to = $s AND m.id <> $id
                ORDER BY coalesce(m.sent_utc, m.sent_at) DESC, m.seq DESC
                """, r => r.GetInt64(0), ("$c", chatId), ("$s", stanza), ("$id", messageId));

        var loaded = LoadMessages(conn, around.Concat(replies).Distinct().ToList());
        if (!loaded.TryGetValue(messageId, out var message)) return null;
        var at = around.IndexOf(messageId);
        if (at < 0) at = 0;
        StoredMessage? Take(long id) => loaded.GetValueOrDefault(id);
        return new MediaContext(
            message,
            title,
            around.Take(at).Select(Take).OfType<StoredMessage>().ToList(),
            around.Skip(at + 1).Select(Take).OfType<StoredMessage>().ToList(),
            replies.Select(Take).OfType<StoredMessage>().ToList());
    }

    private string ThumbPathFor(string sha256) => Path.Combine(Root, ThumbRelative(sha256));

    private static string ThumbRelative(string sha256) => Path.Combine("thumbs", sha256[..2], sha256 + ".jpg");
}
