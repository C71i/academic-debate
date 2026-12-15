using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.IO.Compression;

namespace AcademicDebate.WinUI;

internal sealed record Workspace(long Id, string Name, string LocalPath);
internal sealed record DiscussionFolder(long Id, string Name, string LocalPath);
internal sealed record Discussion(long Id, string Title, string Topic, string Style, string Rigor, long WorkspaceId, long? FolderId, int Intensity, string CustomStyle, string Verdict, long? ParentId);
internal sealed record DebateMessage(long Id, long? AgentId, string Speaker, string Body, string Created, string Sources = "");
internal sealed record Agent(
    long Id,
    string Name,
    string Role,
    string Model,
    string Endpoint,
    string Color,
    string Avatar,
    string Expertise,
    string Instructions,
    double Temperature,
    string KeyReference = "");
internal sealed record DiscussionAgent(Agent Agent, bool ProfileOverride, bool ConnectionOverride, bool UseRoomKey, bool Selected = true);
internal sealed record DebateMemory(string Brief, string Round, string Evidence, string OpenQuestions);
internal sealed record Attachment(long Id, string Name, string Content, string Summary, string Focus, int CompletedChunks, string Status)
{
    public int ChunkCount => (Content.Length + 5999) / 6000;
}
internal sealed record AttachmentProgress(string Name, int CompletedChunks, int ChunkCount, string Status);
internal sealed record SearchHit(string Kind, long RoomId, long? MessageId, string Title, string Detail);
internal sealed record TrashItem(long Id, string BatchId, string Kind, long ItemId, string Name, string DeletedAt, long? WorkspaceId, long? FolderId);
internal sealed record CleanupFile(string Path, long Size, DateTime LastWriteTime);
internal sealed record AgentUsage(string Name, long Calls, long Input, long Output);

internal sealed class DataStore
{
    private readonly SqliteConnection _db;
    public string DataDirectory { get; }
    public string DiscussionsDirectory { get; }
    public string TrashDirectory { get; }
    public string BackupsDirectory { get; }

    public DataStore(string? directory = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (directory is null)
            directory = Environment.GetEnvironmentVariable("ACADEMICDEBATE_DATA_DIR");
        if (directory is null)
        {
            foreach (var configured in new[]
            {
                Path.Combine(local, "AcademicDebateRoom-location.json"),
                Path.Combine(roaming, "AcademicDebateRoom-location.json")
            })
            {
                if (!File.Exists(configured)) continue;
                try
                {
                    var candidate = JsonDocument.Parse(File.ReadAllText(configured)).RootElement.GetProperty("data_dir").GetString();
                    if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                    {
                        directory = candidate;
                        break;
                    }
                }
                catch
                {
                }
            }
        }
        DataDirectory = directory ?? Path.Combine(local, "AcademicDebateRoom");
        var defaultDataDirectory = Path.Combine(local, "AcademicDebateRoom");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ACADEMICDEBATE_DATA_DIR")) &&
            !File.Exists(Path.Combine(DataDirectory, "room.sqlite3")) &&
            File.Exists(Path.Combine(defaultDataDirectory, "room.sqlite3")))
        {
            DataDirectory = defaultDataDirectory;
        }
        Directory.CreateDirectory(DataDirectory);
        ConfigureDirectory(DataDirectory);
        var storagePaths = StoragePathSettings.Load(DataDirectory);
        DiscussionsDirectory = storagePaths.Discussions;
        TrashDirectory = storagePaths.Trash;
        BackupsDirectory = storagePaths.Backups;
        Directory.CreateDirectory(DiscussionsDirectory);
        Directory.CreateDirectory(TrashDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        _db = new SqliteConnection($"Data Source={Path.Combine(DataDirectory, "room.sqlite3")}");
        _db.Open();
        foreach (var pragma in new[] { "PRAGMA journal_mode=WAL", "PRAGMA synchronous=NORMAL", "PRAGMA temp_store=MEMORY" })
        {
            using var command = _db.CreateCommand();
            command.CommandText = pragma;
            using var reader = command.ExecuteReader();
            reader.Read();
        }
        foreach (var statement in """
            CREATE TABLE IF NOT EXISTS rooms (id INTEGER PRIMARY KEY, title TEXT NOT NULL, topic TEXT NOT NULL, style TEXT NOT NULL, rigor TEXT NOT NULL, created TEXT NOT NULL, verdict TEXT NOT NULL DEFAULT '', workspace_id INTEGER NOT NULL DEFAULT 1, parent_room_id INTEGER, parent_message_id INTEGER, folder_id INTEGER, style_intensity INTEGER NOT NULL DEFAULT 50, custom_style TEXT NOT NULL DEFAULT '', agents_initialized INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS workspaces (id INTEGER PRIMARY KEY, name TEXT NOT NULL, created TEXT NOT NULL, local_path TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS folders (id INTEGER PRIMARY KEY, workspace_id INTEGER NOT NULL, name TEXT NOT NULL, created TEXT NOT NULL, local_path TEXT NOT NULL DEFAULT '', UNIQUE(workspace_id,name));
            CREATE TABLE IF NOT EXISTS agents (id INTEGER PRIMARY KEY, name TEXT NOT NULL, role TEXT NOT NULL, model TEXT NOT NULL, endpoint TEXT NOT NULL, color TEXT NOT NULL, avatar TEXT NOT NULL DEFAULT '', expertise TEXT NOT NULL DEFAULT '', instructions TEXT NOT NULL DEFAULT '', temperature REAL NOT NULL DEFAULT 0.7, sort_order INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS room_agents (room_id INTEGER NOT NULL, agent_id INTEGER NOT NULL, profile_override INTEGER NOT NULL DEFAULT 0, name TEXT NOT NULL DEFAULT '', role TEXT NOT NULL DEFAULT '', model TEXT NOT NULL DEFAULT '', endpoint TEXT NOT NULL DEFAULT '', color TEXT NOT NULL DEFAULT '', avatar TEXT NOT NULL DEFAULT '', expertise TEXT NOT NULL DEFAULT '', instructions TEXT NOT NULL DEFAULT '', temperature REAL NOT NULL DEFAULT 0.7, connection_override INTEGER NOT NULL DEFAULT 0, use_room_key INTEGER NOT NULL DEFAULT 0, selected INTEGER NOT NULL DEFAULT 1, created TEXT NOT NULL, PRIMARY KEY(room_id,agent_id));
            CREATE TABLE IF NOT EXISTS messages (id INTEGER PRIMARY KEY, room_id INTEGER NOT NULL, agent_id INTEGER, speaker TEXT NOT NULL, body TEXT NOT NULL, created TEXT NOT NULL, sources TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS notes_state (room_id INTEGER PRIMARY KEY, last_message_id INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS attachments (id INTEGER PRIMARY KEY, room_id INTEGER NOT NULL, name TEXT NOT NULL, content TEXT NOT NULL, summary TEXT NOT NULL DEFAULT '', focus TEXT NOT NULL DEFAULT '', completed_chunks INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT 'pending', created TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS api_usage (id INTEGER PRIMARY KEY, room_id INTEGER NOT NULL, agent_id INTEGER, request_type TEXT NOT NULL, input_tokens INTEGER, output_tokens INTEGER, created TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS trash (id INTEGER PRIMARY KEY, batch_id TEXT NOT NULL, item_kind TEXT NOT NULL, item_id INTEGER NOT NULL, item_name TEXT NOT NULL, deleted_at TEXT NOT NULL, workspace_id INTEGER, folder_id INTEGER, disk_paths TEXT NOT NULL DEFAULT '[]');
            CREATE TABLE IF NOT EXISTS app_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS idx_rooms_workspace ON rooms(workspace_id,deleted_at,id);
            CREATE INDEX IF NOT EXISTS idx_folders_workspace ON folders(workspace_id,deleted_at);
            CREATE INDEX IF NOT EXISTS idx_messages_room_id ON messages(room_id,id);
            CREATE INDEX IF NOT EXISTS idx_messages_agent ON messages(agent_id,room_id);
            CREATE INDEX IF NOT EXISTS idx_room_agents_room ON room_agents(room_id,created);
            CREATE INDEX IF NOT EXISTS idx_attachments_room ON attachments(room_id,id);
            CREATE INDEX IF NOT EXISTS idx_usage_room ON api_usage(room_id,agent_id);
            """.Split(';', StringSplitOptions.RemoveEmptyEntries)) Execute(statement);
        EnsureColumn("rooms", "workspace_id", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn("rooms", "parent_room_id", "INTEGER");
        EnsureColumn("rooms", "parent_message_id", "INTEGER");
        EnsureColumn("rooms", "folder_id", "INTEGER");
        EnsureColumn("rooms", "style_intensity", "INTEGER NOT NULL DEFAULT 50");
        EnsureColumn("rooms", "custom_style", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("rooms", "agents_initialized", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("attachments", "focus", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("messages", "sources", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("agents", "avatar", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("agents", "expertise", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("agents", "instructions", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("agents", "temperature", "REAL NOT NULL DEFAULT 0.7");
        EnsureColumn("agents", "sort_order", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("room_agents", "selected", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn("rooms", "deleted_at", "TEXT");
        EnsureColumn("rooms", "deleted_batch", "TEXT");
        EnsureColumn("folders", "deleted_at", "TEXT");
        EnsureColumn("folders", "deleted_batch", "TEXT");
        EnsureColumn("workspaces", "deleted_at", "TEXT");
        EnsureColumn("workspaces", "deleted_batch", "TEXT");
        EnsureColumn("workspaces", "local_path", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("folders", "local_path", "TEXT NOT NULL DEFAULT ''");
        if (Scalar("SELECT COUNT(*) FROM workspaces") == 0)
            Execute("INSERT INTO workspaces(id,name,created) VALUES(1,'默认工作区',$created)", ("$created", Timestamp()));
        if (Scalar("SELECT COUNT(*) FROM app_meta WHERE key='agent_catalog_v2'") == 0)
        {
            foreach (var preset in AgentCatalog.Presets)
            {
                if (Scalar("SELECT COUNT(*) FROM agents WHERE name=$name", ("$name", preset.Name)) > 0) continue;
                Execute(
                    "INSERT INTO agents(name,role,model,endpoint,color,avatar,expertise,instructions,temperature) VALUES($name,$role,'','',$color,$avatar,$expertise,$instructions,$temperature)",
                    ("$name", preset.Name),
                    ("$role", preset.Role),
                    ("$color", preset.Color),
                    ("$avatar", preset.Avatar),
                    ("$expertise", preset.Expertise),
                    ("$instructions", preset.Instructions),
                    ("$temperature", preset.Temperature));
            }
            Execute("INSERT INTO app_meta(key,value) VALUES('agent_catalog_v2',$created)", ("$created", Timestamp()));
        }
    }

    private void EnsureColumn(string table, string name, string definition)
    {
        using var command = _db.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read()) if (reader.GetString(1) == name) return;
        Execute($"ALTER TABLE {table} ADD COLUMN {name} {definition}");
    }

    private long Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var command = _db.CreateCommand(); command.CommandText = sql;
        foreach (var arg in args) command.Parameters.AddWithValue(arg.Name, arg.Value ?? DBNull.Value);
        return (long)(command.ExecuteScalar() ?? 0L);
    }

    private void Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var command = _db.CreateCommand(); command.CommandText = sql;
        foreach (var arg in args) command.Parameters.AddWithValue(arg.Name, arg.Value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public List<Workspace> Workspaces() => Query("SELECT id,name,local_path FROM workspaces WHERE deleted_at IS NULL ORDER BY id", r => new Workspace(r.GetInt64(0), r.GetString(1), r.GetString(2)));
    public Workspace? GetWorkspace(long id) => Query("SELECT id,name,local_path FROM workspaces WHERE id=$id AND deleted_at IS NULL", r => new Workspace(r.GetInt64(0), r.GetString(1), r.GetString(2)), ("$id", id)).FirstOrDefault();
    public long CreateWorkspace(string name, string localPath = "")
    {
        Execute("INSERT INTO workspaces(name,created,local_path) VALUES($name,$created,$path)", ("$name", name.Trim()), ("$created", Timestamp()), ("$path", NormalizeOptionalPath(localPath)));
        return _db.LastInsertRowId;
    }
    public void RenameWorkspace(long id, string name) => Execute("UPDATE workspaces SET name=$name WHERE id=$id", ("$name", name.Trim()), ("$id", id));
    public void SetWorkspacePath(long id, string path) => Execute("UPDATE workspaces SET local_path=$path WHERE id=$id", ("$path", NormalizeOptionalPath(path)), ("$id", id));
    public List<Discussion> Discussions(long workspaceId, long? folderId = null)
    {
        var filter = folderId is null ? "" : folderId == 0 ? " AND folder_id IS NULL" : " AND folder_id=$folder";
        return Query($"SELECT id,title,topic,style,rigor,workspace_id,folder_id,style_intensity,custom_style,verdict,parent_room_id FROM rooms WHERE workspace_id=$workspace AND deleted_at IS NULL{filter} ORDER BY id DESC", r => ReadDiscussion(r), ("$workspace", workspaceId), ("$folder", folderId));
    }
    public List<DiscussionFolder> Folders(long workspaceId) => Query("SELECT id,name,local_path FROM folders WHERE workspace_id=$id AND deleted_at IS NULL ORDER BY name COLLATE NOCASE", r => new DiscussionFolder(r.GetInt64(0), r.GetString(1), r.GetString(2)), ("$id", workspaceId));
    public DiscussionFolder? GetFolder(long workspaceId, long id) => Query("SELECT id,name,local_path FROM folders WHERE workspace_id=$workspace AND id=$id AND deleted_at IS NULL", r => new DiscussionFolder(r.GetInt64(0), r.GetString(1), r.GetString(2)), ("$workspace", workspaceId), ("$id", id)).FirstOrDefault();
    public long CreateFolder(long workspaceId, string name, string localPath = "")
    {
        Execute("INSERT INTO folders(workspace_id,name,created,local_path) VALUES($workspace,$name,$created,$path)", ("$workspace", workspaceId), ("$name", name.Trim()), ("$created", Timestamp()), ("$path", NormalizeOptionalPath(localPath)));
        return _db.LastInsertRowId;
    }
    public void RenameFolder(long id, string name) => Execute("UPDATE folders SET name=$name WHERE id=$id", ("$name", name.Trim()), ("$id", id));
    public void SetFolderPath(long id, string path) => Execute("UPDATE folders SET local_path=$path WHERE id=$id", ("$path", NormalizeOptionalPath(path)), ("$id", id));

    public List<SearchHit> Search(string query)
    {
        var escaped = "%" + query.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
        var hits = Query("SELECT id,title,topic FROM rooms WHERE deleted_at IS NULL AND parent_room_id IS NULL AND (title LIKE $q ESCAPE '!' OR topic LIKE $q ESCAPE '!') ORDER BY id DESC LIMIT 30",
            r => new SearchHit("讨论", r.GetInt64(0), null, r.GetString(1), r.GetString(2)), ("$q", escaped));
        hits.AddRange(Query("SELECT m.room_id,m.id,r.title,m.body FROM messages m JOIN rooms r ON r.id=m.room_id WHERE r.deleted_at IS NULL AND m.body LIKE $q ESCAPE '!' ORDER BY m.id DESC LIMIT 40",
            r => new SearchHit("发言", r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)), ("$q", escaped)));
        hits.AddRange(Query("SELECT a.room_id,r.title,a.name FROM attachments a JOIN rooms r ON r.id=a.room_id WHERE r.deleted_at IS NULL AND a.name LIKE $q ESCAPE '!' ORDER BY a.id DESC LIMIT 30",
            r => new SearchHit("文件", r.GetInt64(0), null, r.GetString(1), r.GetString(2)), ("$q", escaped)));
        return hits;
    }

    public List<TrashItem> TrashItems() => Query("SELECT id,batch_id,item_kind,item_id,item_name,deleted_at,workspace_id,folder_id FROM trash ORDER BY deleted_at DESC,id DESC",
        r => new TrashItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7)));

    public void MoveToTrash(string kind, long id)
    {
        var batch = Guid.NewGuid().ToString("N");
        var deletedAt = Timestamp();
        long? workspaceId = null;
        long? folderId = null;
        string name;
        List<long> roomIds;
        switch (kind)
        {
            case "workspace":
                var workspace = Workspaces().FirstOrDefault(item => item.Id == id) ?? throw new InvalidOperationException("找不到工作区。");
                name = workspace.Name; workspaceId = id;
                roomIds = Query("SELECT id FROM rooms WHERE workspace_id=$id AND deleted_at IS NULL", r => r.GetInt64(0), ("$id", id));
                break;
            case "folder":
                var folder = Query("SELECT workspace_id,name FROM folders WHERE id=$id AND deleted_at IS NULL", r => (Workspace: r.GetInt64(0), Name: r.GetString(1)), ("$id", id)).FirstOrDefault();
                if (folder == default) throw new InvalidOperationException("找不到文件夹。");
                name = folder.Name; workspaceId = folder.Workspace; folderId = id;
                roomIds = Query("SELECT id FROM rooms WHERE folder_id=$id AND deleted_at IS NULL", r => r.GetInt64(0), ("$id", id));
                break;
            case "room":
                var room = GetDiscussion(id) ?? throw new InvalidOperationException("找不到讨论。");
                name = room.Title; workspaceId = room.WorkspaceId; folderId = room.FolderId;
                roomIds = RoomTreeIds(id);
                break;
            default: throw new InvalidOperationException("不支持移入回收站的项目类型。");
        }
        var sourcePaths = roomIds.Select(roomId => (RoomId: roomId, Path: RoomDirectory(roomId))).Where(entry => Directory.Exists(entry.Path)).ToList();
        var batchDirectory = Path.Combine(TrashDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{batch[..8]}");
        var paths = new Dictionary<long, string>();
        var moved = new List<(string Source, string Target)>();
        try
        {
            foreach (var source in sourcePaths)
            {
                var target = Path.Combine(batchDirectory, source.RoomId.ToString());
                MoveDirectoryDurably(source.Path, target);
                moved.Add((source.Path, target));
                paths[source.RoomId] = target;
            }
        }
        catch
        {
            foreach (var move in moved.AsEnumerable().Reverse())
            {
                if (Directory.Exists(move.Target)) MoveDirectoryDurably(move.Target, move.Source);
            }
            throw;
        }
        Execute("INSERT INTO trash(batch_id,item_kind,item_id,item_name,deleted_at,workspace_id,folder_id,disk_paths) VALUES($batch,$kind,$id,$name,$time,$workspace,$folder,$paths)",
            ("$batch", batch), ("$kind", kind), ("$id", id), ("$name", name), ("$time", deletedAt), ("$workspace", workspaceId), ("$folder", folderId), ("$paths", JsonSerializer.Serialize(paths)));
        if (kind == "workspace")
        {
            Execute("UPDATE workspaces SET deleted_at=$time,deleted_batch=$batch WHERE id=$id AND deleted_at IS NULL", ("$time", deletedAt), ("$batch", batch), ("$id", id));
            Execute("UPDATE folders SET deleted_at=$time,deleted_batch=$batch WHERE workspace_id=$id AND deleted_at IS NULL", ("$time", deletedAt), ("$batch", batch), ("$id", id));
            Execute("UPDATE rooms SET deleted_at=$time,deleted_batch=$batch WHERE workspace_id=$id AND deleted_at IS NULL", ("$time", deletedAt), ("$batch", batch), ("$id", id));
        }
        else if (kind == "folder")
        {
            Execute("UPDATE folders SET deleted_at=$time,deleted_batch=$batch WHERE id=$id AND deleted_at IS NULL", ("$time", deletedAt), ("$batch", batch), ("$id", id));
            Execute("UPDATE rooms SET deleted_at=$time,deleted_batch=$batch WHERE folder_id=$id AND deleted_at IS NULL", ("$time", deletedAt), ("$batch", batch), ("$id", id));
        }
        else
        {
            Execute("WITH RECURSIVE tree(id) AS (SELECT $id UNION ALL SELECT r.id FROM rooms r JOIN tree t ON r.parent_room_id=t.id WHERE r.deleted_at IS NULL) UPDATE rooms SET deleted_at=$time,deleted_batch=$batch WHERE id IN (SELECT id FROM tree) AND deleted_at IS NULL",
                ("$id", id), ("$time", deletedAt), ("$batch", batch));
        }
    }

    public bool RestoreTrash(long trashId, long? targetWorkspaceId = null, long? targetFolderId = null)
    {
        var item = Query("SELECT id,batch_id,item_kind,item_id,item_name,deleted_at,workspace_id,folder_id FROM trash WHERE id=$id",
            r => new TrashItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7)), ("$id", trashId)).FirstOrDefault();
        if (item is null) return false;
        var workspaceIds = Query("SELECT id FROM workspaces WHERE deleted_batch=$batch", r => r.GetInt64(0), ("$batch", item.BatchId));
        var folders = Query("SELECT id,workspace_id FROM folders WHERE deleted_batch=$batch", r => (Id: r.GetInt64(0), Workspace: r.GetInt64(1)), ("$batch", item.BatchId));
        var rooms = Query("SELECT id,workspace_id,folder_id FROM rooms WHERE deleted_batch=$batch", r => (Id: r.GetInt64(0), Workspace: r.GetInt64(1), Folder: r.IsDBNull(2) ? (long?)null : r.GetInt64(2)), ("$batch", item.BatchId));
        var conflict = item.Kind != "workspace" && (item.WorkspaceId is null || !Workspaces().Any(w => w.Id == item.WorkspaceId) && !InBatch("workspaces", item.WorkspaceId.Value, item.BatchId));
        if (item.Kind == "room" && item.FolderId is long originalFolder && !Folders(item.WorkspaceId ?? 0).Any(f => f.Id == originalFolder) && !InBatch("folders", originalFolder, item.BatchId)) conflict = true;
        if (conflict && targetWorkspaceId is null) return false;
        if (targetWorkspaceId is long workspace && !Workspaces().Any(w => w.Id == workspace)) throw new InvalidOperationException("请选择仍存在的工作区。");
        if (targetFolderId is long folder && !Folders(targetWorkspaceId ?? item.WorkspaceId ?? 0).Any(f => f.Id == folder)) throw new InvalidOperationException("请选择该工作区中的有效文件夹。");
        if (conflict && targetWorkspaceId is long destination)
        {
            if (item.Kind == "folder")
            {
                Execute("UPDATE folders SET workspace_id=$workspace WHERE deleted_batch=$batch", ("$workspace", destination), ("$batch", item.BatchId));
                Execute("UPDATE rooms SET workspace_id=$workspace WHERE deleted_batch=$batch", ("$workspace", destination), ("$batch", item.BatchId));
            }
            else
                Execute("UPDATE rooms SET workspace_id=$workspace,folder_id=$folder WHERE deleted_batch=$batch", ("$workspace", destination), ("$folder", targetFolderId), ("$batch", item.BatchId));
        }
        EnsureRestoredFolderNames(item.BatchId);
        var oldPaths = Query("SELECT disk_paths FROM trash WHERE id=$id", r => r.GetString(0), ("$id", trashId)).FirstOrDefault();
        Execute("UPDATE workspaces SET deleted_at=NULL,deleted_batch=NULL WHERE deleted_batch=$batch", ("$batch", item.BatchId));
        Execute("UPDATE folders SET deleted_at=NULL,deleted_batch=NULL WHERE deleted_batch=$batch", ("$batch", item.BatchId));
        Execute("UPDATE rooms SET deleted_at=NULL,deleted_batch=NULL WHERE deleted_batch=$batch", ("$batch", item.BatchId));
        try
        {
            MoveRestoredData(rooms.Select(room => room.Id).ToList(), JsonSerializer.Deserialize<Dictionary<long, string>>(oldPaths ?? "{}") ?? []);
        }
        catch
        {
            foreach (var id in workspaceIds) Execute("UPDATE workspaces SET deleted_at=$time,deleted_batch=$batch WHERE id=$id", ("$time", item.DeletedAt), ("$batch", item.BatchId), ("$id", id));
            foreach (var folderRecord in folders)
            {
                Execute("UPDATE folders SET deleted_at=$time,deleted_batch=$batch,workspace_id=$workspace WHERE id=$id", ("$time", item.DeletedAt), ("$batch", item.BatchId), ("$workspace", folderRecord.Workspace), ("$id", folderRecord.Id));
            }
            foreach (var room in rooms)
            {
                Execute("UPDATE rooms SET deleted_at=$time,deleted_batch=$batch,workspace_id=$workspace,folder_id=$folder WHERE id=$id", ("$time", item.DeletedAt), ("$batch", item.BatchId), ("$workspace", room.Workspace), ("$folder", room.Folder), ("$id", room.Id));
            }
            throw;
        }
        Execute("DELETE FROM trash WHERE id=$id", ("$id", trashId));
        return true;
    }

    public void RestoreAllTrash()
    {
        long? fallbackWorkspaceId = null;
        foreach (var item in TrashItems().OrderBy(item => item.Kind switch { "workspace" => 0, "folder" => 1, _ => 2 }).ToList())
        {
            if (RestoreTrash(item.Id)) continue;
            var targetWorkspace = Workspaces().Any(workspace => workspace.Id == item.WorkspaceId)
                ? item.WorkspaceId
                : fallbackWorkspaceId ??= CreateWorkspace("恢复的项目");
            RestoreTrash(item.Id, targetWorkspace);
        }
    }

    public void PurgeTrash(long trashId)
    {
        var batch = Query("SELECT batch_id,disk_paths FROM trash WHERE id=$id", r => (Batch: r.GetString(0), Paths: r.GetString(1)), ("$id", trashId)).FirstOrDefault();
        if (batch == default) return;
        foreach (var path in JsonSerializer.Deserialize<Dictionary<long, string>>(batch.Paths)?.Values.AsEnumerable() ?? Enumerable.Empty<string>())
        {
            var full = Path.GetFullPath(path);
            if (IsManagedStoragePath(full) && Directory.Exists(full)) Directory.Delete(full, true);
        }
        var rooms = Query("SELECT id FROM rooms WHERE deleted_batch=$batch", r => r.GetInt64(0), ("$batch", batch.Batch));
        foreach (var room in rooms)
        {
            foreach (var table in new[] { "messages", "notes_state", "attachments", "api_usage" }) Execute($"DELETE FROM {table} WHERE room_id=$id", ("$id", room));
            Execute("DELETE FROM rooms WHERE id=$id", ("$id", room));
        }
        Execute("DELETE FROM folders WHERE deleted_batch=$batch", ("$batch", batch.Batch));
        Execute("DELETE FROM workspaces WHERE deleted_batch=$batch", ("$batch", batch.Batch));
        Execute("DELETE FROM trash WHERE id=$id", ("$id", trashId));
    }

    private bool InBatch(string table, long id, string batch) => Scalar($"SELECT COUNT(*) FROM {table} WHERE id=$id AND deleted_batch=$batch", ("$id", id), ("$batch", batch)) > 0;

    private void MoveRestoredData(List<long> roomIds, Dictionary<long, string> oldPaths)
    {
        var moves = new List<(string Source, string Target)>();
        foreach (var id in roomIds)
        {
            if (!oldPaths.TryGetValue(id, out var oldPath) || !Directory.Exists(oldPath) || GetDiscussion(id) is null) continue;
            var source = Path.GetFullPath(oldPath);
            if (!IsManagedStoragePath(source)) throw new InvalidDataException("回收站记录的讨论目录不在应用管理的文件夹中。");
            var target = RoomDirectory(id);
            if (string.Equals(source, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            MergeRestoredDirectory(source, target);
            moves.Add((source, target));
        }
        foreach (var id in roomIds) SyncChat(id);
        foreach (var move in moves) if (Directory.Exists(move.Source)) Directory.Delete(move.Source, true);
    }

    private static void MergeRestoredDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(directory));
            if (Directory.Exists(destination)) MergeRestoredDirectory(directory, destination);
            else CopyDirectory(directory, destination);
        }
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            if (File.Exists(destination) && !File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(destination)))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var extension = Path.GetExtension(file);
                for (var suffix = 1; ; suffix++)
                {
                    destination = Path.Combine(target, $"{name} (恢复 {suffix}){extension}");
                    if (!File.Exists(destination) || File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(destination))) break;
                }
            }
            if (!File.Exists(destination)) File.Copy(file, destination);
        }
    }

    private void EnsureRestoredFolderNames(string batch)
    {
        var folders = Query("SELECT id,workspace_id,name FROM folders WHERE deleted_batch=$batch ORDER BY id", r => (Id: r.GetInt64(0), Workspace: r.GetInt64(1), Name: r.GetString(2)), ("$batch", batch));
        foreach (var group in folders.GroupBy(folder => folder.Workspace))
        {
            var names = Folders(group.Key).Select(folder => folder.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in group)
            {
                var name = folder.Name;
                if (names.Contains(name))
                {
                    var baseName = name + " (恢复)";
                    name = baseName;
                    for (var suffix = 2; names.Contains(name); suffix++) name = $"{baseName} {suffix}";
                    Execute("UPDATE folders SET name=$name WHERE id=$id", ("$name", name), ("$id", folder.Id));
                }
                names.Add(name);
            }
        }
    }

    private List<long> RoomTreeIds(long rootId) => Query("WITH RECURSIVE tree(id) AS (SELECT $id UNION ALL SELECT r.id FROM rooms r JOIN tree t ON r.parent_room_id=t.id WHERE r.deleted_at IS NULL) SELECT id FROM tree",
        r => r.GetInt64(0), ("$id", rootId));

    public void Checkpoint() { using var command = _db.CreateCommand(); command.CommandText = "PRAGMA wal_checkpoint(FULL)"; command.ExecuteScalar(); }

    public static string ExtractBackup(string archivePath)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom", "Restored");
        Directory.CreateDirectory(parent);
        var target = Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(target);
        try
        {
            ZipFile.ExtractToDirectory(archivePath, target);
            var database = Path.Combine(target, "room.sqlite3");
            if (!File.Exists(database)) throw new InvalidDataException("备份包中没有 room.sqlite3。");
            using var check = new SqliteConnection($"Data Source={database}");
            using var command = check.CreateCommand(); command.CommandText = "PRAGMA integrity_check";
            if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("备份数据库完整性检查失败。");
            return target;
        }
        catch { if (Directory.Exists(target)) Directory.Delete(target, true); throw; }
    }

    public static void CreateBackupArchive(string dataDirectory, string discussionsDirectory, string trashDirectory, string target)
    {
        using var archive = ZipFile.Open(target, ZipArchiveMode.Create);
        AddDirectoryToArchive(archive, dataDirectory, "");
        AddExternalDirectory(archive, dataDirectory, discussionsDirectory, "讨论");
        AddExternalDirectory(archive, dataDirectory, trashDirectory, "回收站");
    }

    private static void AddExternalDirectory(ZipArchive archive, string dataDirectory, string directory, string archiveName)
    {
        if (!Directory.Exists(directory)) return;
        var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        AddDirectoryToArchive(archive, full, archiveName);
    }

    private static void AddDirectoryToArchive(ZipArchive archive, string directory, string prefix)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            var entryName = string.IsNullOrWhiteSpace(prefix) ? relative : $"{prefix}/{relative}";
            archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
        }
    }
    public void MoveRoom(long roomId, long? folderId)
    {
        var old = RoomDirectory(roomId);
        Execute("UPDATE rooms SET folder_id=$folder WHERE id=$id", ("$folder", folderId), ("$id", roomId));
        var next = RoomDirectory(roomId);
        if (old != next && Directory.Exists(old) && !Directory.Exists(next))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(next)!);
            Directory.Move(old, next);
        }
        SyncChat(roomId);
    }
    public long CreateDiscussion(string title, string topic, long workspaceId, long? folderId, string style = "默认", string rigor = "常规", int intensity = 50)
    {
        Execute("INSERT INTO rooms(title,topic,style,rigor,created,workspace_id,folder_id,style_intensity) VALUES($title,$topic,$style,$rigor,$created,$workspace,$folder,$intensity)", ("$title", title), ("$topic", topic), ("$style", style), ("$rigor", rigor), ("$created", Timestamp()), ("$workspace", workspaceId), ("$folder", folderId), ("$intensity", intensity));
        var roomId = _db.LastInsertRowId;
        InitializeDiscussionAgents(roomId);
        return roomId;
    }
    public Discussion? GetDiscussion(long id) => Query("SELECT id,title,topic,style,rigor,workspace_id,folder_id,style_intensity,custom_style,verdict,parent_room_id FROM rooms WHERE id=$id AND deleted_at IS NULL", ReadDiscussion, ("$id", id)).FirstOrDefault();
    public void SetTopic(long id, string title, string topic)
    {
        var old = RoomDirectory(id);
        Execute("UPDATE rooms SET title=$title,topic=$topic WHERE id=$id", ("$title", title), ("$topic", topic), ("$id", id));
        var next = RoomDirectory(id);
        if (old != next && Directory.Exists(old) && !Directory.Exists(next))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(next)!);
            Directory.Move(old, next);
        }
        SyncChat(id);
    }

    public static string MigrateDirectory(string source, string target)
    {
        source = Path.GetFullPath(source); target = Path.GetFullPath(target);
        if (source.Equals(target, StringComparison.OrdinalIgnoreCase)) return target;
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || source.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("新数据目录不能嵌套在旧目录中，也不能包含旧目录。");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) throw new InvalidOperationException("请选择空文件夹，避免覆盖现有数据。");
        Directory.CreateDirectory(target);
        foreach (var item in Directory.EnumerateFileSystemEntries(source))
        {
            var dest = Path.Combine(target, Path.GetFileName(item));
            if (Directory.Exists(item)) CopyDirectory(item, dest);
            else File.Copy(item, dest, true);
        }
        if (File.Exists(Path.Combine(target, "room.sqlite3")))
        {
            using var check = new SqliteConnection($"Data Source={Path.Combine(target, "room.sqlite3")}");
            using var command = check.CreateCommand(); command.CommandText = "PRAGMA integrity_check";
            if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidOperationException("复制后的数据库校验失败，原目录未更改。");
        }
        ConfigureDirectory(target);
        return target;
    }

    public static void ConfigureDirectory(string target)
    {
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        })
        {
            try
            {
                Directory.CreateDirectory(root);
                var config = Path.Combine(root, "AcademicDebateRoom-location.json");
                var temporary = config + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(new { data_dir = target }));
                File.Move(temporary, config, true);
            }
            catch
            {
            }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        foreach (var child in Directory.EnumerateDirectories(source)) CopyDirectory(child, Path.Combine(target, Path.GetFileName(child)));
    }

    private static void MoveDirectoryDurably(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(target)) throw new IOException($"目标文件夹已存在：{target}");
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException)
        {
            CopyDirectory(source, target);
            Directory.Delete(source, true);
        }
    }

    internal static void MoveManagedDirectory(string source, string target)
    {
        source = Path.GetFullPath(source);
        target = Path.GetFullPath(target);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("新旧文件夹不能互相包含。");
        if (!Directory.Exists(source)) { Directory.CreateDirectory(target); return; }
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new InvalidOperationException("目标文件夹必须为空。");
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source))
            MoveDirectoryDurably(directory, Path.Combine(target, Path.GetFileName(directory)));
        foreach (var file in Directory.EnumerateFiles(source))
            File.Move(file, Path.Combine(target, Path.GetFileName(file)), true);
        Directory.Delete(source, true);
    }

    private bool IsManagedStoragePath(string path)
    {
        var full = Path.GetFullPath(path);
        return new[] { DataDirectory, DiscussionsDirectory, TrashDirectory }
            .Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .Any(root => full.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }
    public void SetStyle(long id, string style, string rigor, int intensity, string custom) => Execute("UPDATE rooms SET style=$style,rigor=$rigor,style_intensity=$intensity,custom_style=$custom WHERE id=$id", ("$style", style), ("$rigor", rigor), ("$intensity", intensity), ("$custom", custom), ("$id", id));
    public void SetVerdict(long id, string verdict) => Execute("UPDATE rooms SET verdict=$verdict WHERE id=$id", ("$verdict", verdict), ("$id", id));
    public List<DebateMessage> Messages(long roomId) => Query("SELECT id,agent_id,speaker,body,created,sources FROM messages WHERE room_id=$room ORDER BY id", ReadMessage, ("$room", roomId));
    public List<DebateMessage> RecentMessages(long roomId, int limit) => Query($"SELECT id,agent_id,speaker,body,created,sources FROM messages WHERE room_id=$room ORDER BY id DESC LIMIT {Math.Clamp(limit, 1, 500)}", ReadMessage, ("$room", roomId)).AsEnumerable().Reverse().ToList();
    public List<DebateMessage> MessagesBefore(long roomId, long beforeId, int limit) => Query($"SELECT id,agent_id,speaker,body,created,sources FROM messages WHERE room_id=$room AND id<$before ORDER BY id DESC LIMIT {Math.Clamp(limit, 1, 500)}", ReadMessage, ("$room", roomId), ("$before", beforeId)).AsEnumerable().Reverse().ToList();
    public List<DebateMessage> MessagesAfter(long roomId, long afterId, int limit) => Query($"SELECT id,agent_id,speaker,body,created,sources FROM messages WHERE room_id=$room AND id>$after ORDER BY id LIMIT {Math.Clamp(limit, 1, 500)}", ReadMessage, ("$room", roomId), ("$after", afterId));
    public int MessageCount(long roomId) => (int)Scalar("SELECT COUNT(*) FROM messages WHERE room_id=$room", ("$room", roomId));
    public long? LastAgentId(long roomId)
    {
        using var command = _db.CreateCommand(); command.CommandText = "SELECT agent_id FROM messages WHERE room_id=$room AND agent_id IS NOT NULL ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("$room", roomId); var value = command.ExecuteScalar(); return value is long id ? id : null;
    }
    public string LatestModeratorMessage(long roomId) => Query("SELECT body FROM messages WHERE room_id=$room AND agent_id IS NULL ORDER BY id DESC LIMIT 1", r => r.GetString(0), ("$room", roomId)).FirstOrDefault() ?? "";
    public int UnsummarizedCount(long roomId)
    {
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE room_id=$room AND id>(SELECT COALESCE(MAX(last_message_id),0) FROM notes_state WHERE room_id=$room)";
        command.Parameters.AddWithValue("$room", roomId); return Convert.ToInt32(command.ExecuteScalar());
    }

    public List<DebateMessage> UnsummarizedMessages(long roomId, int limit = 16) => Query(
        "SELECT id,agent_id,speaker,body,created,sources FROM messages WHERE room_id=$room AND id>(SELECT COALESCE(MAX(last_message_id),0) FROM notes_state WHERE room_id=$room) ORDER BY id LIMIT $limit",
        ReadMessage,
        ("$room", roomId), ("$limit", Math.Clamp(limit, 1, 100)));
    public void MarkSummarized(long roomId)
    {
        using var command = _db.CreateCommand(); command.CommandText = "INSERT INTO notes_state(room_id,last_message_id) SELECT $room,COALESCE(MAX(id),0) FROM messages WHERE room_id=$room ON CONFLICT(room_id) DO UPDATE SET last_message_id=excluded.last_message_id";
        command.Parameters.AddWithValue("$room", roomId); command.ExecuteNonQuery();
    }
    public (long Calls, long? Input, long? Output, long Unreported) Usage(long roomId)
    {
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT COUNT(*),SUM(input_tokens),SUM(output_tokens),SUM(CASE WHEN input_tokens IS NULL OR output_tokens IS NULL THEN 1 ELSE 0 END) FROM api_usage WHERE room_id=$room";
        command.Parameters.AddWithValue("$room", roomId); using var reader = command.ExecuteReader(); reader.Read();
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? 0 : reader.GetInt64(3));
    }
    public List<AgentUsage> UsageByAgent(long roomId) => Query("SELECT COALESCE(a.name,u.agent_id,'主持人'),COUNT(*),COALESCE(SUM(u.input_tokens),0),COALESCE(SUM(u.output_tokens),0) FROM api_usage u LEFT JOIN agents a ON a.id=u.agent_id WHERE u.room_id=$room GROUP BY u.agent_id ORDER BY COUNT(*) DESC", r => new AgentUsage(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)), ("$room", roomId));
    public long AddMessage(long roomId, long? agentId, string speaker, string body, string sources = "")
    {
        Execute("INSERT INTO messages(room_id,agent_id,speaker,body,created,sources) VALUES($room,$agent,$speaker,$body,$created,$sources)", ("$room", roomId), ("$agent", agentId), ("$speaker", speaker), ("$body", body), ("$created", Timestamp()), ("$sources", sources));
        var id = _db.LastInsertRowId;
        var directory = RoomDirectory(roomId); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chat.md");
        if (!File.Exists(path)) SyncChat(roomId);
        else File.AppendAllText(path, $"\n### {speaker} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n{body}\n", new UTF8Encoding(false));
        return id;
    }
    public string LatestMessageSources(long roomId) =>
        Query("SELECT sources FROM messages WHERE room_id=$room AND sources<>'' ORDER BY id DESC LIMIT 1", r => r.GetString(0), ("$room", roomId)).FirstOrDefault() ?? "";
    public List<Agent> Agents() => Query("SELECT id,name,role,model,endpoint,color,avatar,expertise,instructions,temperature FROM agents ORDER BY sort_order,id", ReadAgent);
    public Agent? GetAgent(long id) => Query("SELECT id,name,role,model,endpoint,color,avatar,expertise,instructions,temperature FROM agents WHERE id=$id", ReadAgent, ("$id", id)).FirstOrDefault();

    public List<DiscussionAgent> DiscussionAgents(long roomId)
    {
        InitializeDiscussionAgents(roomId);
        return Query("""
            SELECT g.id,g.name,g.role,g.model,g.endpoint,g.color,g.avatar,g.expertise,g.instructions,g.temperature,
                   ra.profile_override,ra.name,ra.role,ra.model,ra.endpoint,ra.color,ra.avatar,ra.expertise,ra.instructions,ra.temperature,
                   ra.connection_override,ra.use_room_key,ra.selected
            FROM room_agents ra JOIN agents g ON g.id=ra.agent_id
            WHERE ra.room_id=$room ORDER BY ra.created,g.id
            """, reader =>
        {
            var profileOverride = reader.GetInt32(10) != 0;
            var connectionOverride = reader.GetInt32(20) != 0;
            var useRoomKey = reader.GetInt32(21) != 0;
            string Profile(string inherited, int roomColumn) => profileOverride ? reader.GetString(roomColumn) : inherited;
            string Connection(string inherited, int roomColumn) => connectionOverride ? reader.GetString(roomColumn) : inherited;
            var globalId = reader.GetInt64(0);
            var agent = new Agent(
                globalId,
                Profile(reader.GetString(1), 11),
                Profile(reader.GetString(2), 12),
                Connection(reader.GetString(3), 13),
                Connection(reader.GetString(4), 14),
                Profile(reader.GetString(5), 15),
                Profile(reader.GetString(6), 16),
                Profile(reader.GetString(7), 17),
                Profile(reader.GetString(8), 18),
                profileOverride ? reader.GetDouble(19) : reader.GetDouble(9),
                useRoomKey ? $"room-{roomId}-{globalId}" : "");
            return new DiscussionAgent(agent, profileOverride, connectionOverride, useRoomKey, reader.GetInt32(22) != 0);
        }, ("$room", roomId));
    }

    public void AddDiscussionAgent(long roomId, long agentId)
    {
        InitializeDiscussionAgents(roomId);
        Execute("INSERT OR IGNORE INTO room_agents(room_id,agent_id,created) VALUES($room,$agent,$created)", ("$room", roomId), ("$agent", agentId), ("$created", Timestamp()));
    }

    public void RemoveDiscussionAgent(long roomId, long agentId) =>
        Execute("DELETE FROM room_agents WHERE room_id=$room AND agent_id=$agent", ("$room", roomId), ("$agent", agentId));

    public void SetDiscussionAgentSelected(long roomId, long agentId, bool selected) =>
        Execute("UPDATE room_agents SET selected=$selected WHERE room_id=$room AND agent_id=$agent",
            ("$selected", selected ? 1 : 0), ("$room", roomId), ("$agent", agentId));

    public void SaveDiscussionAgent(long roomId, Agent agent, bool profileOverride, bool connectionOverride, bool useRoomKey)
    {
        Execute("""
            INSERT INTO room_agents(room_id,agent_id,profile_override,name,role,model,endpoint,color,avatar,expertise,instructions,temperature,connection_override,use_room_key,created)
            VALUES($room,$agent,$profile,$name,$role,$model,$endpoint,$color,$avatar,$expertise,$instructions,$temperature,$connection,$roomkey,$created)
            ON CONFLICT(room_id,agent_id) DO UPDATE SET
                profile_override=excluded.profile_override,name=excluded.name,role=excluded.role,
                model=excluded.model,endpoint=excluded.endpoint,color=excluded.color,avatar=excluded.avatar,
                expertise=excluded.expertise,instructions=excluded.instructions,temperature=excluded.temperature,
                connection_override=excluded.connection_override,use_room_key=excluded.use_room_key
            """,
            ("$room", roomId), ("$agent", agent.Id), ("$profile", profileOverride ? 1 : 0),
            ("$name", agent.Name), ("$role", agent.Role), ("$model", agent.Model), ("$endpoint", agent.Endpoint),
            ("$color", agent.Color), ("$avatar", agent.Avatar), ("$expertise", agent.Expertise),
            ("$instructions", agent.Instructions), ("$temperature", agent.Temperature),
            ("$connection", connectionOverride ? 1 : 0), ("$roomkey", useRoomKey ? 1 : 0), ("$created", Timestamp()));
    }

    public Dictionary<long, long> AgentMessageCounts() => Query(
        "SELECT m.agent_id,COUNT(*) FROM messages m JOIN rooms r ON r.id=m.room_id WHERE m.agent_id IS NOT NULL AND r.deleted_at IS NULL GROUP BY m.agent_id",
        reader => (AgentId: reader.GetInt64(0), Count: reader.GetInt64(1)))
        .ToDictionary(item => item.AgentId, item => item.Count);

    public void MoveAgent(long agentId, int offset)
    {
        var ids = Query("SELECT id FROM agents ORDER BY sort_order,id", reader => reader.GetInt64(0));
        var index = ids.IndexOf(agentId);
        var target = index + Math.Sign(offset);
        if (index < 0 || target < 0 || target >= ids.Count) return;
        (ids[index], ids[target]) = (ids[target], ids[index]);
        for (var order = 0; order < ids.Count; order++)
            Execute("UPDATE agents SET sort_order=$order WHERE id=$id", ("$order", order), ("$id", ids[order]));
    }

    private void InitializeDiscussionAgents(long roomId)
    {
        if (Scalar("SELECT agents_initialized FROM rooms WHERE id=$room", ("$room", roomId)) != 0) return;
        Execute("INSERT OR IGNORE INTO room_agents(room_id,agent_id,created) SELECT $room,id,$created FROM agents WHERE model<>'' AND endpoint<>''", ("$room", roomId), ("$created", Timestamp()));
        Execute("UPDATE rooms SET agents_initialized=1 WHERE id=$id", ("$id", roomId));
    }

    public long SaveAgent(Agent agent)
    {
        if (agent.Id == 0)
        {
            Execute("INSERT INTO agents(name,role,model,endpoint,color,avatar,expertise,instructions,temperature,sort_order) VALUES($name,$role,$model,$endpoint,$color,$avatar,$expertise,$instructions,$temperature,(SELECT COALESCE(MAX(sort_order),0)+1 FROM agents))", ("$name", agent.Name), ("$role", agent.Role), ("$model", agent.Model), ("$endpoint", agent.Endpoint), ("$color", agent.Color), ("$avatar", agent.Avatar), ("$expertise", agent.Expertise), ("$instructions", agent.Instructions), ("$temperature", agent.Temperature));
            return _db.LastInsertRowId;
        }
        Execute("UPDATE agents SET name=$name,role=$role,model=$model,endpoint=$endpoint,color=$color,avatar=$avatar,expertise=$expertise,instructions=$instructions,temperature=$temperature WHERE id=$id", ("$name", agent.Name), ("$role", agent.Role), ("$model", agent.Model), ("$endpoint", agent.Endpoint), ("$color", agent.Color), ("$avatar", agent.Avatar), ("$expertise", agent.Expertise), ("$instructions", agent.Instructions), ("$temperature", agent.Temperature), ("$id", agent.Id));
        return agent.Id;
    }
    public void AddUsage(long roomId, long agentId, string type, int? input, int? output) => Execute("INSERT INTO api_usage(room_id,agent_id,request_type,input_tokens,output_tokens,created) VALUES($room,$agent,$type,$input,$output,$created)", ("$room", roomId), ("$agent", agentId), ("$type", type), ("$input", input), ("$output", output), ("$created", Timestamp()));
    public long AddAttachment(long roomId, string name, string content, string focus)
    {
        Execute("INSERT INTO attachments(room_id,name,content,summary,focus,completed_chunks,status,created) VALUES($room,$name,$content,'',$focus,0,'pending',$created)", ("$room", roomId), ("$name", name), ("$content", content), ("$focus", focus), ("$created", Timestamp()));
        return _db.LastInsertRowId;
    }
    public Attachment? PendingAttachment(long roomId) => Query("SELECT id,name,content,summary,focus,completed_chunks,status FROM attachments WHERE room_id=$room AND status!='complete' ORDER BY id DESC LIMIT 1", ReadAttachment, ("$room", roomId)).FirstOrDefault();
    public AttachmentProgress? LatestAttachmentProgress(long roomId) => Query("SELECT name,completed_chunks,((length(content)+5999)/6000),status FROM attachments WHERE room_id=$room ORDER BY id DESC LIMIT 1", r => new AttachmentProgress(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetString(3)), ("$room", roomId)).FirstOrDefault();
    public void SaveAttachmentProgress(long id, string summary, int completedChunks, string status) => Execute("UPDATE attachments SET summary=$summary,completed_chunks=$chunks,status=$status WHERE id=$id", ("$summary", summary), ("$chunks", completedChunks), ("$status", status), ("$id", id));
    public string Notes(long roomId)
    {
        var memoryPath = Path.Combine(MemoryDirectory(roomId), "研究简报.md");
        if (File.Exists(memoryPath)) return File.ReadAllText(memoryPath);
        var path = Path.Combine(RoomDirectory(roomId), "阶段总结.md");
        if (File.Exists(path)) return File.ReadAllText(path);
        var legacy = Path.Combine(DataDirectory, "notes", $"discussion-{roomId}.md");
        return File.Exists(legacy) ? File.ReadAllText(legacy) : "";
    }
    public void SaveNotes(long roomId, string notes)
    {
        var directory = MemoryDirectory(roomId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "研究简报.md"), notes, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(RoomDirectory(roomId), "阶段总结.md"), notes, new UTF8Encoding(false));
        MarkSummarized(roomId);
    }

    public string MemoryDirectory(long roomId)
    {
        var directory = Path.Combine(RoomDirectory(roomId), "记忆");
        Directory.CreateDirectory(directory);
        return directory;
    }

    public DebateMemory Memory(long roomId)
    {
        var directory = MemoryDirectory(roomId);
        string Read(string name)
        {
            var path = Path.Combine(directory, name);
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        var brief = Read("研究简报.md");
        if (string.IsNullOrWhiteSpace(brief))
        {
            var legacy = Path.Combine(RoomDirectory(roomId), "阶段总结.md");
            brief = File.Exists(legacy) ? File.ReadAllText(legacy) : "";
        }
        return new DebateMemory(brief, Read("本轮记录.md"), Read("证据与假设.md"), Read("开放问题.md"));
    }

    public void SaveMemory(long roomId, DebateMemory memory)
    {
        var directory = MemoryDirectory(roomId);
        File.WriteAllText(Path.Combine(directory, "研究简报.md"), memory.Brief, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "本轮记录.md"), memory.Round, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "证据与假设.md"), memory.Evidence, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "开放问题.md"), memory.OpenQuestions, new UTF8Encoding(false));
        var combined = $"# 研究简报\n\n{memory.Brief}\n\n# 本轮记录\n\n{memory.Round}\n\n# 证据与假设\n\n{memory.Evidence}\n\n# 开放问题\n\n{memory.OpenQuestions}\n";
        File.WriteAllText(Path.Combine(directory, "完整记忆.md"), combined, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(RoomDirectory(roomId), "阶段总结.md"), memory.Brief, new UTF8Encoding(false));
        MarkSummarized(roomId);
    }

    public void AppendEvidenceStream(long roomId, string speaker, string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        var path = Path.Combine(MemoryDirectory(roomId), "证据流水.md");
        if (!File.Exists(path)) File.WriteAllText(path, "# 证据流水\n\n", new UTF8Encoding(false));
        File.AppendAllText(path, $"## {speaker} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n{content.Trim()}\n\n", new UTF8Encoding(false));
    }
    public long? ParentMessageId(long roomId)
    {
        using var command = _db.CreateCommand(); command.CommandText = "SELECT parent_message_id FROM rooms WHERE id=$id"; command.Parameters.AddWithValue("$id", roomId);
        var value = command.ExecuteScalar(); return value is null or DBNull ? null : (long)value;
    }
    public long Branch(long roomId, long messageId, string title)
    {
        var source = GetDiscussion(roomId) ?? throw new InvalidOperationException("找不到讨论。");
        var messages = Messages(roomId).Where(m => m.Id <= messageId).ToList();
        if (messages.Count == 0) throw new InvalidOperationException("找不到分支起点。");
        Execute("INSERT INTO rooms(title,topic,style,rigor,created,workspace_id,parent_room_id,parent_message_id,folder_id,style_intensity,custom_style) VALUES($title,$topic,$style,$rigor,$created,$workspace,$parent,$message,$folder,$intensity,$custom)", ("$title", title), ("$topic", source.Topic), ("$style", source.Style), ("$rigor", source.Rigor), ("$created", Timestamp()), ("$workspace", source.WorkspaceId), ("$parent", roomId), ("$message", messageId), ("$folder", source.FolderId), ("$intensity", source.Intensity), ("$custom", source.CustomStyle));
        var branchId = _db.LastInsertRowId;
        DiscussionAgents(roomId);
        Execute("INSERT OR IGNORE INTO room_agents(room_id,agent_id,profile_override,name,role,model,endpoint,color,avatar,expertise,instructions,temperature,connection_override,use_room_key,selected,created) SELECT $branch,agent_id,profile_override,name,role,model,endpoint,color,avatar,expertise,instructions,temperature,connection_override,use_room_key,selected,$created FROM room_agents WHERE room_id=$source", ("$branch", branchId), ("$source", roomId), ("$created", Timestamp()));
        Execute("UPDATE rooms SET agents_initialized=1 WHERE id=$id", ("$id", branchId));
        foreach (var msg in messages) Execute("INSERT INTO messages(room_id,agent_id,speaker,body,created,sources) VALUES($room,$agent,$speaker,$body,$created,$sources)", ("$room", branchId), ("$agent", msg.AgentId), ("$speaker", msg.Speaker), ("$body", msg.Body), ("$created", msg.Created), ("$sources", msg.Sources));
        SyncChat(branchId); return branchId;
    }
    public string RoomDirectory(long id)
    {
        var room = GetDiscussion(id) ?? throw new InvalidOperationException("找不到讨论。");
        var workspace = Workspaces().First(w => w.Id == room.WorkspaceId).Name;
        var folder = room.FolderId is null ? "未分类" : Folders(room.WorkspaceId).FirstOrDefault(f => f.Id == room.FolderId)?.Name ?? "未分类";
        return Path.Combine(DiscussionsDirectory, $"{room.WorkspaceId}-{Safe(workspace)}", $"{room.FolderId ?? 0}-{Safe(folder)}", $"{id}-{Safe(room.Title)}");
    }
    public string ResearchDirectoryForRoom(long roomId)
    {
        var room = GetDiscussion(roomId) ?? throw new InvalidOperationException("找不到讨论。");
        var folder = room.FolderId is long folderId ? GetFolder(room.WorkspaceId, folderId) : null;
        if (!string.IsNullOrWhiteSpace(folder?.LocalPath)) return folder.LocalPath;
        return GetWorkspace(room.WorkspaceId)?.LocalPath ?? "";
    }
    public void SyncChat(long id)
    {
        var room = GetDiscussion(id); if (room is null) return;
        var directory = RoomDirectory(id); Directory.CreateDirectory(directory);
        var builder = new StringBuilder($"# {room.Title}\n\n议题：{room.Topic}\n风格：{room.Style} · {room.Rigor} · 强度 {room.Intensity}%\n\n## 讨论记录\n");
        foreach (var message in Messages(id))
        {
            builder.Append($"\n### {message.Speaker} · {message.Created}\n\n{message.Body}\n");
            if (!string.IsNullOrWhiteSpace(message.Sources)) builder.Append($"\n资料：{message.Sources}\n");
        }
        File.WriteAllText(Path.Combine(directory, "chat.md"), builder.ToString(), new UTF8Encoding(false));
    }
    public void Export(long roomId, string path, long? messageId = null)
    {
        var room = GetDiscussion(roomId) ?? throw new InvalidOperationException("找不到讨论。");
        var messages = Messages(roomId).Where(m => messageId is null || m.Id == messageId).ToList();
        if (messageId is not null && messages.Count == 0) throw new InvalidOperationException("找不到发言。");
        WriteExport(room, messages, path);
    }
    public void ExportAgent(long roomId, long agentId, string path)
    {
        var room = GetDiscussion(roomId) ?? throw new InvalidOperationException("找不到讨论。");
        var messages = Messages(roomId).Where(message => message.AgentId == agentId).ToList();
        if (messages.Count == 0) throw new InvalidOperationException("该 AI 在此讨论中还没有发言。");
        WriteExport(room, messages, path);
    }
    public void ExportSelected(long roomId, IReadOnlySet<long> messageIds, string path)
    {
        var room = GetDiscussion(roomId) ?? throw new InvalidOperationException("找不到讨论。");
        var messages = Messages(roomId).Where(message => messageIds.Contains(message.Id)).ToList();
        if (messages.Count == 0) throw new InvalidOperationException("请先选择至少一条发言。");
        WriteExport(room, messages, path);
    }
    private static void WriteExport(Discussion room, List<DebateMessage> messages, string path)
    {
        string output;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".json":
                output = JsonSerializer.Serialize(new { title = room.Title, topic = room.Topic, messages = messages.Select(message => new { speaker = message.Speaker, agentId = message.AgentId, created = message.Created, content = message.Body, sources = message.Sources }) }, new JsonSerializerOptions { WriteIndented = true });
                break;
            case ".txt":
                output = string.Join("\n\n", messages.Select(message => $"{message.Speaker} · {message.Created}\n{message.Body}{(string.IsNullOrWhiteSpace(message.Sources) ? "" : $"\n资料：{message.Sources.Replace('\n', '、')}")}"));
                break;
            default:
                var markdown = new StringBuilder($"# {room.Title}\n\n议题：{room.Topic}\n\n");
                foreach (var message in messages)
                {
                    markdown.Append($"## {message.Speaker} · {message.Created}\n\n{message.Body}\n\n");
                    if (!string.IsNullOrWhiteSpace(message.Sources)) markdown.Append($"资料：{message.Sources.Replace('\n', '、')}\n\n");
                }
                output = markdown.ToString();
                break;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, output, new UTF8Encoding(false));
    }
    public void Dispose() => _db.Dispose();

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var command = _db.CreateCommand(); command.CommandText = sql;
        foreach (var arg in args) command.Parameters.AddWithValue(arg.Name, arg.Value ?? DBNull.Value);
        using var reader = command.ExecuteReader(); var result = new List<T>(); while (reader.Read()) result.Add(map(reader)); return result;
    }
    private static Discussion ReadDiscussion(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.GetInt32(7), r.GetString(8), r.GetString(9), r.IsDBNull(10) ? null : r.GetInt64(10));
    private static Agent ReadAgent(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        r.GetString(4),
        r.GetString(5),
        r.GetString(6),
        r.GetString(7),
        r.GetString(8),
        r.GetDouble(9));
    private static Attachment ReadAttachment(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetString(6));
    private static DebateMessage ReadMessage(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.IsDBNull(1) ? null : r.GetInt64(1),
        r.GetString(2),
        r.GetString(3),
        r.GetString(4),
        r.IsDBNull(5) ? "" : r.GetString(5));
    private static string Timestamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    private static string Safe(string value) => Regex.Replace(value, "[<>:\"/\\\\|?*\\x00-\\x1f]", "_").Trim(' ', '.');
    private static string NormalizeOptionalPath(string value) =>
        string.IsNullOrWhiteSpace(value) ? "" : Path.GetFullPath(value.Trim());
}
