using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace AcademicDebate.WinUI;

public sealed class ResizeSplitter : UserControl
{
    public void SetResizeCursor() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    public void ClearResizeCursor() => ProtectedCursor = null;
}

internal sealed class NavigationNode(string key, string kind, long id, string title, string glyph)
{
    public string Key { get; } = key;
    public string Kind { get; } = kind;
    public long Id { get; } = id;
    public string Title { get; } = title;
    public string Glyph { get; } = glyph;
    public List<NavigationNode> Children { get; } = [];
}

internal sealed record WorkspaceContextResult(string Text, IReadOnlyList<string> Files);

internal sealed record AppPreferences(
    string Theme,
    int FontSize,
    int MaxOutputTokens,
    double LeftWidth,
    double OverviewWidth,
    bool LeftVisible,
    bool OverviewVisible,
    string AgentSortMode = "usage",
    bool StructuredSpeech = true,
    double SettingsWidth = 1180,
    double SettingsHeight = 820,
    bool? ReadWorkspaceFiles = true,
    string MinerUTier = "standard",
    bool? DiscussionControlsExpanded = false,
    bool? ToolsExpanded = false,
    bool? TopicExpanded = false,
    int ControlLayoutVersion = 2,
    bool? SummaryExpanded = false,
    int LastTurnCount = 6,
    bool? ComposerDeckExpanded = false,
    string DiscussionMode = "roundtable");

public sealed partial class MainWindow : Window
{
    private DataStore _store = new();
    private int _fontSize = 16;
    private int _maxOutputTokens = 1800;
    private string _theme = "system";
    private string _agentSortMode = "usage";
    private bool _structuredSpeech = true;
    private bool _running;
    private bool _busy;
    private int _turnsLeft;
    private int _aiSinceSummary;
    private long? _roomId;
    private long _workspaceId;
    private long? _treeFolderId;
    private bool _treeFolderSelected;
    private bool _treeInitialized;
    private readonly HashSet<string> _expandedTreeNodes = [];
    private long? _pendingMessageId;
    private long _oldestMessageId;
    private int _renderedMessageCount;
    private bool _selectionMode;
    private readonly HashSet<long> _selectedMessages = [];
    private bool _leftPaneVisible = true;
    private bool _overviewVisible = true;
    private bool _participantsExpanded = true;
    private double _leftPaneWidth = 250;
    private double _overviewPaneWidth = 300;
    private int _draggingSplitter;
    private double _dragStartX;
    private double _dragStartWidth;
    private double _settingsWidth = 1180;
    private double _settingsHeight = 820;
    private bool _readWorkspaceFiles = true;
    private string _minerUTier = "standard";
    private bool _discussionControlsExpanded;
    private bool _moreToolsExpanded;
    private bool _topicExpanded;
    private bool _summaryExpanded;
    private int _lastTurnCount = 6;
    private bool _preferencesReady;
    private bool _composerDeckExpanded;
    private DebateMessage? _quotedMessage;
    private string _discussionMode = "roundtable";
    private readonly Dictionary<long, (Border Row, Border State, ProgressRing Activity, CheckBox Selected)> _participantVisuals = [];
    private readonly HashSet<long> _selectedAgentIds = [];
    private Dictionary<long, Agent> _roomAgentLookup = [];
    private long? _activeAgentId;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;
    private string _pendingSearchQuery = "";

    public MainWindow()
    {
        InitializeComponent();
        AppLog.Initialize(_store.DataDirectory);
        AppLog.Info($"MainWindow initializing; data={_store.DataDirectory}");
        if (AppWindow.Presenter is OverlappedPresenter mainPresenter)
        {
            mainPresenter.IsResizable = true;
            mainPresenter.IsMaximizable = true;
        }
        ExtendsContentIntoTitleBar = false;
        LoadPreferences();
        TurnCountBox.Value = _lastTurnCount;
        SelectDiscussionMode(_discussionMode);
        _preferencesReady = true;
        SavePreferences();
        RootGrid.RequestedTheme = _theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        AiClient.DataDirectory = _store.DataDirectory;
        _workspaceId = _store.Workspaces().FirstOrDefault()?.Id ?? 1;
        LoadAgents();
        ApplyDiscussionControlLayout();
        UpdateDiscussionControlSummary();
        ApplyTopicLayout();
        ApplySummaryLayout();
        ApplyComposerDeckLayout();
        LoadDiscussions();
        ApplyPaneLayout();
        UpdateView();
    }

    private void LoadDiscussions(long? selectId = null)
    {
        foreach (var node in DiscussionTree.RootNodes) CaptureExpanded(node);
        DiscussionTree.RootNodes.Clear();
        var query = SearchBox.Text.Trim();
        var rooms = _store.Workspaces().SelectMany(workspace => _store.Discussions(workspace.Id)).ToList();
        var matchingIds = rooms.Where(room => query.Length == 0 || room.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || room.Topic.Contains(query, StringComparison.CurrentCultureIgnoreCase)).Select(room => room.Id).ToHashSet();
        if (query.Length > 0)
        {
            var roomById = rooms.ToDictionary(room => room.Id);
            foreach (var id in matchingIds.ToArray())
            {
                var parent = roomById[id].ParentId;
                while (parent is long parentId && roomById.TryGetValue(parentId, out var parentRoom) && matchingIds.Add(parentId)) parent = parentRoom.ParentId;
            }
        }
        foreach (var workspace in _store.Workspaces())
        {
            var root = new NavigationNode($"workspace:{workspace.Id}", "workspace", workspace.Id, workspace.Name, "▣");
            var workspaceRooms = rooms.Where(room => room.WorkspaceId == workspace.Id).ToList();
            foreach (var folder in _store.Folders(workspace.Id))
            {
                var folderNode = new NavigationNode($"folder:{folder.Id}", "folder", folder.Id, folder.Name, "📁");
                AddRoomNodes(folderNode, workspaceRooms.Where(room => room.FolderId == folder.Id).ToList(), workspaceRooms, matchingIds, query.Length == 0);
                if (query.Length == 0 || folderNode.Children.Count > 0) root.Children.Add(folderNode);
            }
            var unfiled = new NavigationNode($"unfiled:{workspace.Id}", "folder", 0, "未分类", "📁");
            AddRoomNodes(unfiled, workspaceRooms.Where(room => room.FolderId is null).ToList(), workspaceRooms, matchingIds, query.Length == 0);
            if (query.Length == 0 || unfiled.Children.Count > 0) root.Children.Add(unfiled);
            if (query.Length == 0 || root.Children.Count > 0) DiscussionTree.RootNodes.Add(CreateTreeNode(root));
        }
        _treeInitialized = true;
        var targetRoomId = selectId ?? _roomId;
        if (targetRoomId is long roomId)
        {
            var selectedNode = FindTreeNode(roomId);
            if (selectedNode is not null)
            {
                ExpandAncestors(selectedNode);
                DiscussionTree.SelectedNode = selectedNode;
                var room = _store.GetDiscussion(roomId);
                if (room is not null) { _workspaceId = room.WorkspaceId; _treeFolderId = room.FolderId; _treeFolderSelected = true; }
                SelectDiscussion(roomId);
                return;
            }
        }
        DiscussionTree.SelectedNode = null;
        if (selectId is null && targetRoomId is null) SelectDiscussion(null);
    }

    private void AddRoomNodes(NavigationNode parent, List<Discussion> candidates, List<Discussion> allRooms, HashSet<long> matchingIds, bool showAll)
    {
        foreach (var room in candidates.Where(room => room.ParentId is null && (showAll || matchingIds.Contains(room.Id))))
        {
            var node = new NavigationNode($"room:{room.Id}", "room", room.Id, room.Title, "▤");
            AddBranches(node, room.Id, allRooms, matchingIds, showAll);
            parent.Children.Add(node);
        }
    }

    private static void AddBranches(NavigationNode parent, long parentRoomId, List<Discussion> allRooms, HashSet<long> matchingIds, bool showAll)
    {
        foreach (var room in allRooms.Where(room => room.ParentId == parentRoomId && (showAll || matchingIds.Contains(room.Id))))
        {
            var node = new NavigationNode($"room:{room.Id}", "room", room.Id, room.Title, "↳");
            AddBranches(node, room.Id, allRooms, matchingIds, showAll);
            parent.Children.Add(node);
        }
    }

    private TreeViewNode CreateTreeNode(NavigationNode item)
    {
        var searchExpand = SearchBox.Text.Trim().Length > 0 && item.Children.Count > 0;
        var node = new TreeViewNode { Content = item, IsExpanded = searchExpand || _expandedTreeNodes.Contains(item.Key) || (!_treeInitialized && item.Kind == "workspace" && item.Id == _workspaceId) };
        foreach (var child in item.Children) node.Children.Add(CreateTreeNode(child));
        return node;
    }

    private void CaptureExpanded(TreeViewNode node)
    {
        if (node.Content is NavigationNode item && node.IsExpanded) _expandedTreeNodes.Add(item.Key);
        else if (node.Content is NavigationNode collapsed) _expandedTreeNodes.Remove(collapsed.Key);
        foreach (var child in node.Children) CaptureExpanded(child);
    }

    private TreeViewNode? FindTreeNode(long roomId)
    {
        foreach (var root in DiscussionTree.RootNodes)
            if (FindTreeNode(root, roomId) is { } found) return found;
        return null;
    }

    private static TreeViewNode? FindTreeNode(TreeViewNode node, long roomId)
    {
        if (node.Content is NavigationNode { Kind: "room", Id: var id } && id == roomId) return node;
        foreach (var child in node.Children)
            if (FindTreeNode(child, roomId) is { } found) return found;
        return null;
    }

    private static void ExpandAncestors(TreeViewNode node)
    {
        var parent = node.Parent;
        while (parent is not null) { parent.IsExpanded = true; parent = parent.Parent; }
    }

    private void LoadAgents(long? selectedId = null)
    {
        var previous = selectedId ?? (AgentBox.SelectedItem as ComboBoxItem)?.Tag as long?;
        AgentBox.Items.Clear();
        var entries = _roomId is long roomId
            ? _store.DiscussionAgents(roomId)
            : _store.Agents().Select(agent => new DiscussionAgent(agent, false, false, false)).ToList();
        var agents = SortAgents(entries.Where(item => _roomId is null || item.Selected).Select(item => item.Agent));
        foreach (var agent in agents) AgentBox.Items.Add(new ComboBoxItem { Content = agent.Name, Tag = agent.Id });
        AgentBox.SelectedItem = AgentBox.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (long)item.Tag! == previous) ?? AgentBox.Items.FirstOrDefault();
        RefreshParticipants();
        UpdateDiscussionControlSummary();
    }

    private void SelectDiscussion(long? roomId)
    {
        ClearQuote();
        _roomId = roomId;
        ChatPanel.Children.Clear();
        _oldestMessageId = 0;
        _renderedMessageCount = 0;
        LoadOlderButton.Visibility = Visibility.Collapsed;
        if (roomId is long id)
        {
            var room = _store.GetDiscussion(id);
            if (room is not null)
            {
                DiscussionTitle.Text = room.Title;
                DiscussionMeta.Text = $"{room.Style}表达 · {room.Rigor}审查 · 强度 {room.Intensity}% · 本机保存";
                var recent = _pendingMessageId is long targetMessage ? _store.MessagesBefore(id, targetMessage + 1, 50).Concat(_store.MessagesAfter(id, targetMessage, 50)).DistinctBy(message => message.Id).ToList() : _store.RecentMessages(id, 100);
                foreach (var message in recent) AddMessageCard(message);
                _oldestMessageId = recent.FirstOrDefault()?.Id ?? 0;
                LoadOlderButton.Visibility = _store.MessageCount(id) > recent.Count ? Visibility.Visible : Visibility.Collapsed;
                if (_pendingMessageId is long target && ChatPanel.Children.OfType<Border>().FirstOrDefault(card => Equals(card.Tag, target)) is { } targetCard)
                {
                    targetCard.StartBringIntoView();
                    _pendingMessageId = null;
                }
                _aiSinceSummary = _store.UnsummarizedCount(id);
                SummaryText.Text = string.IsNullOrWhiteSpace(_store.Notes(id)) ? "讨论达到一定轮次后生成阶段总结。" : _store.Notes(id);
                var parentMessage = _store.ParentMessageId(id);
                if (parentMessage is not null) StatusText.Text = "分支讨论";
            }
        }
        else
        {
            DiscussionTitle.Text = "输入研究问题，或新建讨论";
            DiscussionMeta.Text = "讨论会保存在本机 SQLite 数据库";
            TopicText.Text = "新建讨论后显示研究议题。";
            SummaryText.Text = "尚无总结";
        }
        UpdateWorkspaceSourceIndicator();
        var latestSources = roomId is long sourceRoom ? _store.LatestMessageSources(sourceRoom) : "";
        RoundSourcesText.Text = string.IsNullOrWhiteSpace(latestSources)
            ? "尚无资料读取记录"
            : latestSources.Replace('\n', '、');
        MessageBox.Text = "";
        LoadAgents();
        UpdateView();
    }

    private void UpdateView()
    {
        var room = _roomId is long id ? _store.GetDiscussion(id) : null;
        var messageCount = room is null ? 0 : _store.MessageCount(room.Id);
        OverviewStats.Text = $"{(messageCount + 1) / 2} 轮 · {messageCount} 条发言";
        TopicText.Text = room?.Topic ?? "新建讨论后显示研究议题。";
        OverviewStatus.Text = _busy ? "AI 正在处理" : _running ? $"轮流讨论中 · 剩余 {_turnsLeft} 次发言" : room is null ? "等待选题" : "本机已保存";
        OverviewStatusBadge.Background = _busy || _running ? ThemeBrush("SoftCoralBrush") : ThemeBrush("SoftAccentBrush");
        OverviewStatus.Foreground = _busy || _running ? ThemeBrush("CoralBrush") : ThemeBrush("AccentBrush");
        var usage = _roomId is long roomId ? _store.Usage(roomId) : (Calls: 0L, Input: (long?)null, Output: (long?)null, Unreported: 0L);
        var known = (usage.Input ?? 0) + (usage.Output ?? 0);
        UsageText.Content = usage.Calls == 0 ? "Token：暂无" : $"Token：{known:N0}";
        ToolTipService.SetToolTip(UsageText, usage.Calls == 0
            ? "本讨论还没有 Token 用量记录"
            : $"共调用 {usage.Calls} 次；服务未报告用量的请求 {usage.Unreported} 次。点击查看各 AI 明细。");
        var file = room is null ? null : _store.LatestAttachmentProgress(room.Id);
        FileProgressText.Text = file is null ? "尚无待分析文件" : file.Status == "complete"
            ? $"{file.Name} · 已完成 {file.ChunkCount} 段"
            : $"{file.Name} · 已完成 {file.CompletedChunks}/{file.ChunkCount} 段";
        if (file is null)
        {
            ResumeFileButton.Content = "分析下一段";
            ResumeFileButton.IsEnabled = false;
            ToolTipService.SetToolTip(ResumeFileButton, "先导入文件；长文档会自动切分");
        }
        else if (file.Status == "complete" || file.CompletedChunks >= file.ChunkCount)
        {
            ResumeFileButton.Content = "文件已分析完成";
            ResumeFileButton.IsEnabled = false;
            ToolTipService.SetToolTip(ResumeFileButton, $"{file.Name} 的 {file.ChunkCount} 段已全部完成");
        }
        else
        {
            var next = Math.Clamp(file.CompletedChunks + 1, 1, file.ChunkCount);
            ResumeFileButton.Content = $"分析第 {next}/{file.ChunkCount} 段";
            ResumeFileButton.IsEnabled = !_busy && !_running;
            ToolTipService.SetToolTip(ResumeFileButton, $"{file.Name} · 每次只发送当前一段给 AI");
            if (!_moreToolsExpanded) ToolsToggle.Content = $"工具 {next}/{file.ChunkCount} ▾";
        }
        SaveStatusText.Text = room is null ? "● 自动保存已启用" : "● 自动保存";
        var configuredCount = ConfiguredAgents().Count;
        var requiredAgents = _discussionMode == "debate" ? 2 : 1;
        RunButton.IsEnabled = room is not null && !_busy && !_running && configuredCount >= requiredAgents;
        CallButton.IsEnabled = room is not null && !_busy && configuredCount > 0;
        PauseButton.IsEnabled = _busy || _running;
        PauseButton.Content = _running || _busy ? "暂停" : "已暂停";
        PauseButton.Visibility = _busy || _running ? Visibility.Visible : Visibility.Collapsed;
        RunButton.Content = _running
            ? "进行中"
            : _discussionMode == "independent" ? "分别作答" : _discussionMode == "debate" ? "开始辩论" : "开始讨论";
        NewDiscussionButton.IsEnabled = !_busy;
        DiscussionTree.IsEnabled = !_busy;
        ChatEmptyState.Visibility = ChatPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MemoryButton.IsEnabled = room is not null;
        ExportButton.IsEnabled = room is not null;
        StyleButton.IsEnabled = room is not null;
    }

    private async void UsageDetails_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId) return;
        var rows = _store.UsageByAgent(roomId);
        var content = rows.Count == 0 ? "此讨论还没有可用的 Token 用量记录。" : string.Join("\n", rows.Select(row => $"{row.Name}：{row.Calls} 次 · 输入 {row.Input:N0} · 输出 {row.Output:N0}"));
        await ShowMessage("本讨论的 AI 用量", content, "关闭");
    }

    private void RefreshParticipants()
    {
        if (ParticipantsPanel is null) return;
        var activeAgentId = _activeAgentId;
        _activeAgentId = null;
        _participantVisuals.Clear();
        ParticipantsPanel.Children.Clear();
        var participantList = _roomId is long roomId
            ? _store.DiscussionAgents(roomId)
            : _store.Agents().Select(agent => new DiscussionAgent(agent, false, false, false)).ToList();
        _selectedAgentIds.Clear();
        foreach (var selected in participantList.Where(item => item.Selected)) _selectedAgentIds.Add(selected.Agent.Id);
        _roomAgentLookup = participantList
            .Select(item => item.Agent)
            .DistinctBy(agent => agent.Id)
            .ToDictionary(agent => agent.Id);
        var order = SortAgents(participantList.Select(item => item.Agent)).Select(agent => agent.Id).Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        var participants = participantList.OrderBy(item => order[item.Agent.Id]).ToList();
        var participantIndex = 0;
        foreach (var participant in participants)
        {
            var agent = participant.Agent;
            var configured = !string.IsNullOrWhiteSpace(agent.Model) && !string.IsNullOrWhiteSpace(agent.Endpoint);
            var rowContent = new Grid { Padding = new Thickness(9) };
            rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var selected = new CheckBox
            {
                Tag = agent.Id,
                IsChecked = participant.Selected,
                IsEnabled = _roomId is not null && configured,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            ToolTipService.SetToolTip(selected, _roomId is null ? "进入具体讨论后可勾选本轮角色" : configured ? "勾选后出现在讨论控制台" : "请先配置模型服务");
            selected.Checked += ParticipantSelection_Changed;
            selected.Unchecked += ParticipantSelection_Changed;
            rowContent.Children.Add(selected);
            var avatarText = string.IsNullOrWhiteSpace(agent.Avatar) ? agent.Name[..Math.Min(1, agent.Name.Length)] : agent.Avatar;
            var avatar = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = BrushFromHex(agent.Color), Child = new TextBlock { Text = avatarText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)) } };
            var info = new StackPanel { Margin = new Thickness(9, 0, 0, 0), Spacing = 2 };
            var source = _roomId is null ? "默认" : participant.ProfileOverride || participant.ConnectionOverride ? "本讨论" : "默认";
            var state = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = !configured ? ThemeBrush("NavigationInputBrush") : source == "本讨论" ? ThemeBrush("SoftCoralBrush") : ThemeBrush("SoftAccentBrush"),
                BorderBrush = !configured ? ThemeBrush("NavigationSecondaryBrush") : source == "本讨论" ? ThemeBrush("CoralBrush") : ThemeBrush("AccentBrush"),
                BorderThickness = new Thickness(configured ? 0 : 1)
            };
            var activity = new ProgressRing
            {
                Width = 14,
                Height = 14,
                IsActive = false,
                Visibility = Visibility.Collapsed,
                Foreground = ThemeBrush("CoralBrush")
            };
            var indicator = new Grid
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            indicator.Children.Add(state);
            indicator.Children.Add(activity);
            var nameRow = new Grid();
            nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nameRow.Children.Add(new TextBlock { Text = agent.Name, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(indicator, 1);
            nameRow.Children.Add(indicator);
            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(agent.Expertise) ? agent.Role : agent.Expertise, FontSize = 10, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("NavigationSecondaryBrush"), MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(avatar, 1);
            rowContent.Children.Add(avatar);
            Grid.SetColumn(info, 2);
            rowContent.Children.Add(info);
            var row = new Border { Opacity = participant.Selected ? 1 : 0.62, Background = ThemeBrush("CardSurfaceBrush"), BorderBrush = ThemeBrush("DividerBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), ContextFlyout = AgentMenu(participant), Child = rowContent };
            row.PointerEntered += (_, _) => { if (_activeAgentId != agent.Id) row.Background = ThemeBrush("CardHoverBrush"); };
            row.PointerExited += (_, _) => row.Background = _activeAgentId == agent.Id ? ThemeBrush("SoftCoralBrush") : ThemeBrush("CardSurfaceBrush");
            ToolTipService.SetToolTip(row, string.IsNullOrWhiteSpace(agent.Model) ? agent.Role : $"{agent.Role}\n模型：{agent.Model}\n{source}设置");
            ToolTipService.SetToolTip(state, !configured ? "尚未配置模型或接口" : $"{source}模型设置");
            ToolTipService.SetToolTip(activity, $"{agent.Name} 正在产出");
            _participantVisuals[agent.Id] = (row, state, activity, selected);
            ParticipantsPanel.Children.Add(row);
            AnimateIn(row, Math.Min(participantIndex * 0.035, 0.22));
            participantIndex++;
        }
        UpdateSelectedRolesText();
        SetAgentActivity(activeAgentId);
    }

    private void ParticipantSelection_Changed(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || sender is not CheckBox { Tag: long agentId } selected) return;
        var enabled = selected.IsChecked == true;
        _store.SetDiscussionAgentSelected(roomId, agentId, enabled);
        if (enabled) _selectedAgentIds.Add(agentId); else _selectedAgentIds.Remove(agentId);
        if (_participantVisuals.TryGetValue(agentId, out var visual)) visual.Row.Opacity = enabled ? 1 : 0.62;
        UpdateSelectedRolesText();
        DispatcherQueue.TryEnqueue(() =>
        {
            LoadAgents(enabled ? agentId : null);
            UpdateView();
        });
    }

    private void UpdateSelectedRolesText()
    {
        if (SelectedRolesText is null) return;
        var ready = _selectedAgentIds.Count(id =>
            _roomAgentLookup.TryGetValue(id, out var agent) &&
            !string.IsNullOrWhiteSpace(agent.Model) &&
            !string.IsNullOrWhiteSpace(agent.Endpoint));
        SelectedRolesText.Text = _roomId is null
            ? $"默认角色库 · {_roomAgentLookup.Count} 个"
            : $"已选 {_selectedAgentIds.Count}/{_roomAgentLookup.Count} · 可用 {ready}";
    }

    private void SetAgentActivity(long? agentId)
    {
        if (_activeAgentId == agentId) return;
        _activeAgentId = agentId;
        foreach (var visual in _participantVisuals.Values)
        {
            visual.Activity.IsActive = false;
            visual.Activity.Visibility = Visibility.Collapsed;
            visual.State.Visibility = Visibility.Visible;
            visual.Row.Background = ThemeBrush("CardSurfaceBrush");
            visual.Row.BorderBrush = ThemeBrush("DividerBrush");
            visual.Row.BorderThickness = new Thickness(1);
        }
        if (agentId is not long id || !_participantVisuals.TryGetValue(id, out var active)) return;
        active.Activity.Visibility = Visibility.Visible;
        active.Activity.IsActive = true;
        active.State.Visibility = Visibility.Collapsed;
        active.Row.Background = ThemeBrush("SoftCoralBrush");
        active.Row.BorderBrush = ThemeBrush("CoralBrush");
        active.Row.BorderThickness = new Thickness(1);
        AnimateIn(active.Row);
        active.Row.StartBringIntoView();
    }

    private void RoleCollapse_Click(object sender, RoutedEventArgs e)
    {
        _participantsExpanded = !_participantsExpanded;
        ParticipantsPanel.Visibility = _participantsExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_participantsExpanded) AnimateIn(ParticipantsPanel);
        RoleCollapseButton.Content = _participantsExpanded ? "⌃" : "⌄";
        ToolTipService.SetToolTip(RoleCollapseButton, _participantsExpanded ? "折叠参与角色" : "展开参与角色");
    }

    private List<Agent> SortAgents(IEnumerable<Agent> source)
    {
        var agents = source.DistinctBy(agent => agent.Id).ToList();
        var manual = _store.Agents().Select((agent, index) => (agent.Id, index)).ToDictionary(item => item.Id, item => item.index);
        if (_agentSortMode == "usage")
        {
            var counts = _store.AgentMessageCounts();
            return agents.OrderByDescending(agent => counts.GetValueOrDefault(agent.Id))
                .ThenBy(agent => manual.GetValueOrDefault(agent.Id, int.MaxValue))
                .ToList();
        }
        return agents.OrderBy(agent => manual.GetValueOrDefault(agent.Id, int.MaxValue)).ToList();
    }

    private void AddMessageCard(DebateMessage message)
    {
        var own = message.AgentId is null;
        var agent = message.AgentId is long id
            ? _roomAgentLookup.GetValueOrDefault(id) ?? _store.GetAgent(id)
            : null;
        var color = own ? "#18776b" : agent?.Color ?? "#586a65";
        var card = new Grid();
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var selection = new CheckBox { Tag = message.Id, IsChecked = _selectedMessages.Contains(message.Id), Visibility = _selectionMode ? Visibility.Visible : Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0) };
        selection.Checked += MessageSelection_Changed;
        selection.Unchecked += MessageSelection_Changed;
        card.Children.Add(selection);
        var avatarText = agent is null || string.IsNullOrWhiteSpace(agent.Avatar) ? message.Speaker[..Math.Min(1, message.Speaker.Length)] : agent.Avatar;
        var avatar = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = BrushFromHex(color), Child = new TextBlock { Text = avatarText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)) } };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var info = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        info.Children.Add(new TextBlock { Text = message.Speaker, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        info.Children.Add(new TextBlock { Text = message.Created, FontSize = 10, Foreground = ThemeBrush("NavigationSecondaryBrush") });
        header.Children.Add(avatar); Grid.SetColumn(info, 1); header.Children.Add(info);
        var content = CreateMessageContent(message.Body);
        var stack = new StackPanel { Spacing = 10 }; stack.Children.Add(header); stack.Children.Add(content);
        if (!string.IsNullOrWhiteSpace(message.Sources))
        {
            stack.Children.Add(new Border
            {
                Padding = new Thickness(9, 6, 9, 6),
                Background = ThemeBrush("SoftAccentBrush"),
                CornerRadius = new CornerRadius(7),
                Child = new TextBlock
                {
                    Text = $"本轮资料 · {message.Sources.Replace('\n', '、')}",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeBrush("AccentBrush")
                }
            });
        }
        Grid.SetColumn(stack, 1); card.Children.Add(stack);
        var border = new Border
        {
            Tag = message.Id,
            MaxWidth = own ? 760 : 940,
            Padding = new Thickness(14),
            Margin = new Thickness(2, 1, 2, 4),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = own ? ThemeBrush("AccentBrush") : ThemeBrush("MessageOutlineBrush"),
            Child = card
        };
        border.ContextFlyout = MessageMenu(message);
        border.Background = own ? ThemeBrush("UserMessageBrush") : ThemeBrush("CardSurfaceBrush");
        border.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        ChatPanel.Children.Add(border);
        AnimateIn(border);
        _renderedMessageCount++;
    }

    private UIElement CreateMessageContent(string body)
    {
        var panel = new StackPanel { Spacing = 7 };
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();
        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            panel.Children.Add(CreateRichTextBlock(string.Join(" ", paragraph), _fontSize, ThemeBrush("NavigationTextBrush")));
            paragraph.Clear();
        }
        for (var index = 0; index < lines.Length; index++)
        {
            var raw = lines[index];
            var line = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) { FlushParagraph(); continue; }
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var code = new StringBuilder();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.AppendLine(lines[index]);
                    index++;
                }
                panel.Children.Add(new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    Background = ThemeBrush("NavigationInputBrush"),
                    CornerRadius = new CornerRadius(7),
                    Child = new TextBlock
                    {
                        Text = code.ToString().TrimEnd(),
                        FontFamily = new FontFamily("Cascadia Mono"),
                        FontSize = Math.Max(11, _fontSize - 2),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                });
                continue;
            }
            if (line.TrimStart().StartsWith("|", StringComparison.Ordinal) &&
                index + 1 < lines.Length && IsMarkdownTableSeparator(lines[index + 1]))
            {
                FlushParagraph();
                var tableLines = new List<string> { line };
                index++;
                while (index < lines.Length && lines[index].TrimStart().StartsWith("|", StringComparison.Ordinal))
                {
                    tableLines.Add(lines[index]);
                    index++;
                }
                index--;
                panel.Children.Add(CreateMarkdownTable(tableLines));
                continue;
            }
            var heading = Regex.Match(line, @"^(#{1,6})\s+(.+)$");
            if (heading.Success)
            {
                FlushParagraph();
                var level = heading.Groups[1].Value.Length;
                var headingSize = _fontSize + (level == 1 ? 5 : level == 2 ? 3 : 1);
                var headingBlock = CreateRichTextBlock(heading.Groups[2].Value, headingSize, ThemeBrush("AccentBrush"), Microsoft.UI.Text.FontWeights.SemiBold);
                headingBlock.Margin = new Thickness(0, level <= 2 ? 7 : 4, 0, 1);
                panel.Children.Add(headingBlock);
                continue;
            }
            if (Regex.IsMatch(line, @"^\s*[-*+]\s+"))
            {
                FlushParagraph();
                var item = Regex.Replace(line, @"^\s*[-*+]\s+", "");
                var bullet = CreateRichTextBlock("• " + item, _fontSize, ThemeBrush("NavigationTextBrush"));
                bullet.Margin = new Thickness(7, 0, 0, 0);
                panel.Children.Add(bullet);
                continue;
            }
            if (Regex.IsMatch(line, @"^\s*\d+[.)]\s+"))
            {
                FlushParagraph();
                var numbered = CreateRichTextBlock(line.Trim(), _fontSize, ThemeBrush("NavigationTextBrush"));
                numbered.Margin = new Thickness(7, 0, 0, 0);
                panel.Children.Add(numbered);
                continue;
            }
            if (line.TrimStart().StartsWith(">", StringComparison.Ordinal))
            {
                FlushParagraph();
                var quote = CreateRichTextBlock(line.TrimStart()[1..].TrimStart(), _fontSize, ThemeBrush("NavigationSecondaryBrush"));
                panel.Children.Add(new Border
                {
                    BorderBrush = ThemeBrush("AccentBrush"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(9, 2, 0, 2),
                    Child = quote
                });
                continue;
            }
            if (Regex.IsMatch(line.Trim(), @"^([-*_])\1\1+$"))
            {
                FlushParagraph();
                panel.Children.Add(new Border { Height = 1, Background = ThemeBrush("DividerBrush"), Margin = new Thickness(0, 4, 0, 4) });
                continue;
            }
            paragraph.Add(line.Trim());
        }
        FlushParagraph();
        if (panel.Children.Count == 0)
            panel.Children.Add(new TextBlock { Text = "（空发言）", Foreground = ThemeBrush("NavigationSecondaryBrush") });
        return panel;
    }

    private RichTextBlock CreateRichTextBlock(
        string text,
        double fontSize,
        Brush foreground,
        Windows.UI.Text.FontWeight? fontWeight = null)
    {
        var block = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = fontSize,
            Foreground = foreground,
            IsTextSelectionEnabled = true
        };
        var paragraph = new Paragraph();
        AddInlineRuns(paragraph, text, fontSize, foreground, fontWeight);
        block.Blocks.Add(paragraph);
        return block;
    }

    private void AddInlineRuns(
        Paragraph paragraph,
        string text,
        double fontSize,
        Brush foreground,
        Windows.UI.Text.FontWeight? fontWeight)
    {
        var tokenPattern = new Regex(@"(\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\([^)]+\)|(?<!\*)\*[^*]+\*(?!\*))");
        var cursor = 0;
        foreach (Match match in tokenPattern.Matches(text))
        {
            if (match.Index > cursor)
                paragraph.Inlines.Add(new Run { Text = text[cursor..match.Index], Foreground = foreground, FontWeight = fontWeight ?? Microsoft.UI.Text.FontWeights.Normal });
            var token = match.Value;
            if (token.StartsWith("**", StringComparison.Ordinal) && token.EndsWith("**", StringComparison.Ordinal))
            {
                paragraph.Inlines.Add(new Run { Text = token[2..^2], Foreground = foreground, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            }
            else if (token.StartsWith('`') && token.EndsWith('`'))
            {
                paragraph.Inlines.Add(new Run
                {
                    Text = token[1..^1],
                    Foreground = ThemeBrush("CoralBrush"),
                    FontFamily = new FontFamily("Cascadia Mono"),
                    FontSize = Math.Max(11, fontSize - 1)
                });
            }
            else if (token.StartsWith('*') && token.EndsWith('*'))
            {
                paragraph.Inlines.Add(new Run { Text = token[1..^1], Foreground = foreground, FontStyle = Windows.UI.Text.FontStyle.Italic });
            }
            else
            {
                var linkMatch = Regex.Match(token, @"^\[([^\]]+)\]\(([^)]+)\)$");
                if (linkMatch.Success && Uri.TryCreate(linkMatch.Groups[2].Value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    var hyperlink = new Hyperlink { NavigateUri = uri };
                    hyperlink.Inlines.Add(new Run { Text = linkMatch.Groups[1].Value });
                    paragraph.Inlines.Add(hyperlink);
                }
                else paragraph.Inlines.Add(new Run { Text = token, Foreground = foreground });
            }
            cursor = match.Index + match.Length;
        }
        if (cursor < text.Length)
            paragraph.Inlines.Add(new Run { Text = text[cursor..], Foreground = foreground, FontWeight = fontWeight ?? Microsoft.UI.Text.FontWeights.Normal });
    }

    private UIElement CreateMarkdownTable(IReadOnlyList<string> lines)
    {
        string[] Cells(string line) => line.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
        var rows = lines.Select(Cells).ToList();
        var header = rows[0];
        var data = rows.Skip(2).ToList();
        var columnCount = Math.Max(1, rows.Max(row => row.Length));
        var grid = new Grid { MinWidth = Math.Max(280, columnCount * 105) };
        for (var column = 0; column < columnCount; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var allRows = new List<string[]> { header };
        allRows.AddRange(data);
        for (var rowIndex = 0; rowIndex < allRows.Count; rowIndex++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < columnCount; column++)
            {
                var value = column < allRows[rowIndex].Length ? allRows[rowIndex][column] : "";
                var cell = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6),
                    Background = rowIndex == 0 ? ThemeBrush("SoftAccentBrush") : rowIndex % 2 == 0 ? ThemeBrush("CardHoverBrush") : ThemeBrush("CardSurfaceBrush"),
                    BorderBrush = ThemeBrush("DividerBrush"),
                    BorderThickness = new Thickness(0.5),
                    Child = CreateRichTextBlock(
                        value,
                        Math.Max(11, _fontSize - 1),
                        ThemeBrush("NavigationTextBrush"),
                        rowIndex == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : null)
                };
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled
        };
    }

    private static bool IsMarkdownTableSeparator(string line)
    {
        var cells = line.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
        return cells.Length > 0 && cells.All(cell => Regex.IsMatch(cell, @"^:?-{3,}:?$"));
    }

    private MenuFlyout DiscussionMenu(long roomId)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem("重命名", roomId, RenameDiscussion_Click));
        menu.Items.Add(MenuItem("移动到文件夹…", roomId, MoveDiscussion_Click));
        menu.Items.Add(MenuItem("打开数据文件夹", roomId, OpenDiscussionFolder_Click));
        menu.Items.Add(MenuItem("导出讨论…", roomId, ExportDiscussion_Click));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("移到回收站", roomId, TrashDiscussion_Click));
        return menu;
    }

    private void DiscussionTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not NavigationNode item) return;
        var node = FindTreeNodeByKey(item.Key);
        if (node is null) return;
        SetTreeContext(node);
        if (item.Kind == "room") SelectDiscussion(item.Id);
        else SelectDiscussion(null);
    }

    private void TreeNode_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not NavigationNode item) return;
        var node = FindTreeNodeByKey(item.Key);
        if (node is null) return;
        DiscussionTree.SelectedNode = node;
        SetTreeContext(node);
        var menu = new MenuFlyout();
        if (item.Kind == "workspace")
        {
            menu.Items.Add(TreeNodeAction("重命名工作区…", item, RenameWorkspace_Click));
            menu.Items.Add(TreeNodeAction("设置资料文件夹…", item, SetWorkspaceFolder_Click));
            menu.Items.Add(TreeNodeAction("在资源管理器中打开", item, OpenWorkspaceFolder_Click));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuAction("新建讨论", NewDiscussion_Click));
            menu.Items.Add(MenuAction("新建文件夹", AddFolder_Click));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(TreeTrashAction(item));
        }
        else if (item.Kind == "folder")
        {
            if (item.Id > 0)
            {
                menu.Items.Add(TreeNodeAction("重命名文件夹…", item, RenameFolder_Click));
                menu.Items.Add(TreeNodeAction("设置资料文件夹…", item, SetFolderFolder_Click));
                menu.Items.Add(TreeNodeAction("在资源管理器中打开", item, OpenFolderFolder_Click));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            else
            {
                var workspaceNode = node;
                while (workspaceNode.Parent is not null) workspaceNode = workspaceNode.Parent;
                if (workspaceNode.Content is NavigationNode { Kind: "workspace" } workspaceItem)
                {
                    menu.Items.Add(TreeNodeAction("设置工作区资料文件夹…", workspaceItem, SetWorkspaceFolder_Click));
                    menu.Items.Add(TreeNodeAction("打开工作区资料目录", workspaceItem, OpenWorkspaceFolder_Click));
                    menu.Items.Add(new MenuFlyoutSeparator());
                }
            }
            menu.Items.Add(MenuAction("在此文件夹新建讨论", NewDiscussion_Click));
            menu.Items.Add(MenuAction("新建文件夹", AddFolder_Click));
            if (item.Id > 0)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(TreeTrashAction(item));
            }
        }
        else menu = DiscussionMenu(item.Id);
        if (SearchBox.Text.Length > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = "清除搜索" };
            clear.Click += (_, _) => SearchBox.Text = "";
            menu.Items.Add(clear);
        }
        if (menu.Items.Count > 0) menu.ShowAt(element, e.GetPosition(element));
        e.Handled = true;
    }

    private static MenuFlyoutItem MenuAction(string text, RoutedEventHandler handler)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += handler;
        return item;
    }

    private static MenuFlyoutItem TreeNodeAction(string text, NavigationNode node, RoutedEventHandler handler)
    {
        var item = new MenuFlyoutItem { Text = text, Tag = node };
        item.Click += handler;
        return item;
    }

    private MenuFlyoutItem TreeTrashAction(NavigationNode node)
    {
        var item = new MenuFlyoutItem { Text = "移到回收站", Tag = node };
        item.Click += MoveTreeNodeToTrash_Click;
        return item;
    }

    private async void MoveTreeNodeToTrash_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode node) return;
        await MoveToTrashAsync(node.Kind, node.Id, node.Title);
    }

    private async void RenameWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "workspace" } node ||
            _store.GetWorkspace(node.Id) is not { } workspace) return;
        var input = new TextBox { Text = workspace.Name, MaxLength = 100 };
        var dialog = new ContentDialog { Title = "重命名工作区", Content = input, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        try
        {
            _store.RenameWorkspace(node.Id, input.Text);
            LoadDiscussions();
            SelectTreeNodeByKey($"workspace:{node.Id}");
            StatusText.Text = "工作区名称已更新。";
        }
        catch (Exception error) { await ShowMessage("重命名失败", error.Message, "关闭"); }
    }

    private async void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "folder", Id: > 0 } node ||
            _store.GetFolder(_workspaceId, node.Id) is not { } folder) return;
        var input = new TextBox { Text = folder.Name, MaxLength = 100 };
        var dialog = new ContentDialog { Title = "重命名文件夹", Content = input, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        try
        {
            _store.RenameFolder(node.Id, input.Text);
            LoadDiscussions();
            SelectTreeNodeByKey($"folder:{node.Id}");
            StatusText.Text = "文件夹名称已更新。";
        }
        catch (Exception error) { await ShowMessage("重命名失败", error.Message, "关闭"); }
    }

    private async void SetWorkspaceFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "workspace" } node) return;
        var path = await PickFolderAsync("选择工作区资料文件夹");
        if (path is null) return;
        _store.SetWorkspacePath(node.Id, path);
        LoadDiscussions();
        SelectTreeNodeByKey($"workspace:{node.Id}");
        UpdateWorkspaceSourceIndicator();
        StatusText.Text = "工作区资料文件夹已更新。";
    }

    private async void SetFolderFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "folder", Id: > 0 } node) return;
        var path = await PickFolderAsync("选择文件夹资料文件夹");
        if (path is null) return;
        _store.SetFolderPath(node.Id, path);
        LoadDiscussions();
        SelectTreeNodeByKey($"folder:{node.Id}");
        UpdateWorkspaceSourceIndicator();
        StatusText.Text = "文件夹资料目录已更新。";
    }

    private async void OpenWorkspaceFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "workspace" } node) return;
        var path = _store.GetWorkspace(node.Id)?.LocalPath ?? "";
        if (string.IsNullOrWhiteSpace(path)) { await ShowMessage("尚未设置资料文件夹", "右键工作区并选择“设置资料文件夹”。", "关闭"); return; }
        await OpenStorageFolderAsync(path);
    }

    private async void OpenFolderFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NavigationNode { Kind: "folder", Id: > 0 } node) return;
        var path = _store.GetFolder(_workspaceId, node.Id)?.LocalPath ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            path = _store.GetWorkspace(_workspaceId)?.LocalPath ?? "";
        }
        if (string.IsNullOrWhiteSpace(path)) { await ShowMessage("尚未设置资料文件夹", "右键文件夹并选择“设置资料文件夹”。", "关闭"); return; }
        await OpenStorageFolderAsync(path);
    }

    private async void TrashDiscussion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long id || _store.GetDiscussion(id) is not { } room) return;
        await MoveToTrashAsync("room", id, room.Title);
    }

    private async Task MoveToTrashAsync(string kind, long id, string name)
    {
        try
        {
            _store.MoveToTrash(kind, id);
            if (_roomId is long current && _store.GetDiscussion(current) is null) _roomId = null;
            LoadDiscussions();
            StatusText.Text = $"“{name}”已移到回收站。";
        }
        catch (Exception error) { await ShowMessage("移入回收站失败", error.Message, "关闭"); }
    }

    private async void Trash_Click(object sender, RoutedEventArgs e)
    {
        while (true)
        {
            var items = _store.TrashItems();
            if (items.Count == 0) { await ShowMessage("回收站", "回收站为空。", "关闭"); return; }
            var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 420, MinWidth = 420 };
            foreach (var item in items)
            {
                var type = item.Kind switch { "workspace" => "工作区", "folder" => "文件夹", _ => "讨论" };
                list.Items.Add(new ListViewItem { Tag = item, Content = $"{type} · {item.Name} · {item.DeletedAt}" });
            }
            var restoreAll = new Button { Content = "全部恢复", HorizontalAlignment = HorizontalAlignment.Left };
            var purgeAll = new Button { Content = "清空回收站", HorizontalAlignment = HorizontalAlignment.Left };
            var form = new StackPanel { Spacing = 8 };
            form.Children.Add(new TextBlock { Text = "选择项目可批量恢复或永久删除。" }); form.Children.Add(list);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(restoreAll); actions.Children.Add(purgeAll); form.Children.Add(actions);
            var action = "";
            var dialog = new ContentDialog { Title = "回收站", Content = form, PrimaryButtonText = "恢复所选", SecondaryButtonText = "永久删除所选", CloseButtonText = "关闭", XamlRoot = Content.XamlRoot };
            restoreAll.Click += (_, _) => { action = "restore-all"; dialog.Hide(); };
            purgeAll.Click += (_, _) => { action = "purge-all"; dialog.Hide(); };
            var result = await dialog.ShowAsync();
            var selected = list.SelectedItems.OfType<ListViewItem>().Select(row => row.Tag).OfType<TrashItem>().ToList();
            if (action == "restore-all")
            {
                try { _store.RestoreAllTrash(); LoadDiscussions(); }
                catch (Exception error) { await ShowMessage("恢复未完成", $"部分项目仍在回收站中，可修复文件占用或权限后重试。\n\n{error.Message}", "关闭"); }
                continue;
            }
            if (action == "purge-all")
            {
                if (!await ConfirmPermanentDeleteAsync($"将永久删除回收站中的 {items.Count} 项及其本地讨论文件，无法撤销。")) continue;
                foreach (var item in items) _store.PurgeTrash(item.Id);
                continue;
            }
            if (result == ContentDialogResult.Primary)
            {
                foreach (var item in selected) await RestoreTrashItemAsync(item);
                LoadDiscussions();
                continue;
            }
            if (result == ContentDialogResult.Secondary)
            {
                if (selected.Count == 0) { await ShowMessage("未选择项目", "先选择要永久删除的项目。", "确定"); continue; }
                if (!await ConfirmPermanentDeleteAsync($"将永久删除所选 {selected.Count} 项及其本地讨论文件，无法撤销。")) continue;
                foreach (var item in selected) _store.PurgeTrash(item.Id);
                if (_roomId is long current && _store.GetDiscussion(current) is null) _roomId = null;
                LoadDiscussions();
                continue;
            }
            return;
        }
    }

    private async Task RestoreTrashItemAsync(TrashItem item)
    {
        try
        {
            if (_store.RestoreTrash(item.Id)) return;
        }
        catch (Exception error)
        {
            await ShowMessage("恢复失败", $"项目仍保留在回收站中，可修复文件占用或权限后重试。\n\n{error.Message}", "关闭");
            return;
        }
        var workspaces = _store.Workspaces();
        var workspace = new ComboBox { Header = "恢复到工作区", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var entry in workspaces) workspace.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Id });
        if (workspace.Items.Count > 0) workspace.SelectedIndex = 0;
        var folder = new ComboBox { Header = "恢复到文件夹", HorizontalAlignment = HorizontalAlignment.Stretch };
        folder.Items.Add(new ComboBoxItem { Content = "未分类", Tag = 0L });
        var name = new TextBox { Header = "新工作区名称", Text = "恢复的讨论" };
        void UpdateFolders()
        {
            folder.Items.Clear(); folder.Items.Add(new ComboBoxItem { Content = "未分类", Tag = 0L });
            if (workspace.SelectedItem is ComboBoxItem { Tag: long workspaceId })
                foreach (var entry in _store.Folders(workspaceId)) folder.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Id });
            folder.SelectedIndex = 0;
        }
        workspace.SelectionChanged += (_, _) => UpdateFolders();
        UpdateFolders();
        var form = new StackPanel { Spacing = 8 };
        if (workspaces.Count == 0) form.Children.Add(name);
        else form.Children.Add(workspace);
        if (item.Kind == "room" && workspaces.Count > 0) form.Children.Add(folder);
        var dialog = new ContentDialog { Title = "原位置不可用", Content = form, PrimaryButtonText = "恢复", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var targetWorkspace = workspace.SelectedItem is ComboBoxItem { Tag: long selectedId } ? selectedId : _store.CreateWorkspace(string.IsNullOrWhiteSpace(name.Text) ? "恢复的讨论" : name.Text.Trim());
        long? targetFolder = item.Kind == "room" && folder.SelectedItem is ComboBoxItem { Tag: long folderId } && folderId > 0 ? folderId : null;
        try { _store.RestoreTrash(item.Id, targetWorkspace, targetFolder); }
        catch (Exception error) { await ShowMessage("恢复失败", $"项目仍保留在回收站中，可修复文件占用或权限后重试。\n\n{error.Message}", "关闭"); }
    }

    private async Task<bool> ConfirmPermanentDeleteAsync(string message)
    {
        var dialog = new ContentDialog { Title = "永久删除", Content = message, PrimaryButtonText = "永久删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private TreeViewNode? FindTreeNodeByKey(string key)
    {
        foreach (var root in DiscussionTree.RootNodes)
            if (FindTreeNodeByKey(root, key) is { } found) return found;
        return null;
    }

    private static TreeViewNode? FindTreeNodeByKey(TreeViewNode node, string key)
    {
        if (node.Content is NavigationNode item && item.Key == key) return node;
        foreach (var child in node.Children)
            if (FindTreeNodeByKey(child, key) is { } found) return found;
        return null;
    }

    private void SelectTreeNodeByKey(string key)
    {
        if (FindTreeNodeByKey(key) is not { } node) return;
        ExpandAncestors(node);
        DiscussionTree.SelectedNode = node;
        SetTreeContext(node);
        SelectDiscussion(null);
    }

    private void SetTreeContext(TreeViewNode node)
    {
        var root = node;
        while (root.Parent is not null) root = root.Parent;
        if (root.Content is NavigationNode workspace) _workspaceId = workspace.Id;
        var item = node.Content as NavigationNode;
        _treeFolderSelected = item?.Kind == "folder" || item?.Kind == "room";
        _treeFolderId = item?.Kind == "folder" && item.Id > 0 ? item.Id : null;
        if (item?.Kind == "room")
        {
            var parent = node.Parent;
            while (parent?.Content is NavigationNode ancestor && ancestor.Kind != "workspace")
            {
                if (ancestor.Kind == "folder" && ancestor.Id > 0) _treeFolderId = ancestor.Id;
                parent = parent.Parent;
            }
        }
    }

    private MenuFlyout MessageMenu(DebateMessage message)
    {
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "复制", Tag = message.Body, Icon = new SymbolIcon(Symbol.Copy) };
        copy.Click += CopyMessage_Click;
        menu.Items.Add(copy);
        var quote = new MenuFlyoutItem { Text = "引用此条", Tag = message };
        quote.Click += QuoteMessage_Click;
        menu.Items.Add(quote);
        menu.Items.Add(MenuItem("导出此条", message.Id, ExportMessageMenu_Click));
        menu.Items.Add(MenuItem("多选", message.Id, BeginSelection_Click));
        if (message.AgentId is long agentId)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuItem("选中此 AI", agentId, SelectAgentMessages_Click));
            menu.Items.Add(MenuItem("导出此 AI", agentId, ExportAgentMessages_Click));
        }
        if (message.AgentId is not null)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuItem("创建分支", message.Id, BranchMenu_Click));
        }
        return menu;
    }

    private MenuFlyout AgentMenu(DiscussionAgent participant)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem(_roomId is null ? "配置默认角色与 AI…" : "配置本讨论的角色与 AI…", participant.Agent.Id, ConfigureAgent_Click));
        if (_roomId is not null && (participant.ProfileOverride || participant.ConnectionOverride))
            menu.Items.Add(MenuItem("恢复为默认设置", participant.Agent.Id, ResetDiscussionAgent_Click));
        if (_roomId is not null)
            menu.Items.Add(MenuItem("从本讨论移除", participant.Agent.Id, RemoveDiscussionAgent_Click));
        return menu;
    }

    private void BeginSelection_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long messageId) return;
        _selectedMessages.Clear(); _selectedMessages.Add(messageId); _selectionMode = true;
        RefreshMessageSelection();
    }

    private void SelectAgentMessages_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || (sender as FrameworkElement)?.Tag is not long agentId) return;
        _selectedMessages.Clear();
        foreach (var message in _store.Messages(roomId).Where(message => message.AgentId == agentId)) _selectedMessages.Add(message.Id);
        _selectionMode = true;
        RenderMessages();
        RefreshMessageSelection();
    }

    private void MessageSelection_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: long messageId } checkBox) return;
        if (checkBox.IsChecked == true) _selectedMessages.Add(messageId);
        else _selectedMessages.Remove(messageId);
        UpdateSelectionToolbar();
    }

    private void RefreshMessageSelection()
    {
        foreach (var card in ChatPanel.Children.OfType<Border>())
        {
            if (card.Child is not Grid grid) continue;
            var checkBox = grid.Children.OfType<CheckBox>().FirstOrDefault();
            if (checkBox is null) continue;
            checkBox.Visibility = _selectionMode ? Visibility.Visible : Visibility.Collapsed;
            checkBox.IsChecked = checkBox.Tag is long id && _selectedMessages.Contains(id);
        }
        UpdateSelectionToolbar();
    }

    private void UpdateSelectionToolbar()
    {
        SelectionToolbar.Visibility = _selectionMode ? Visibility.Visible : Visibility.Collapsed;
        SelectedCountText.Text = $"已选 {_selectedMessages.Count} 条发言";
    }

    private void ExitSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectionMode = false; _selectedMessages.Clear(); RefreshMessageSelection();
    }

    private async void ExportSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || _selectedMessages.Count == 0) return;
        var path = await PickExportPathAsync($"{SafeFileName(DiscussionTitle.Text)}-所选发言");
        if (path is null) return;
        _store.ExportSelected(roomId, _selectedMessages, path);
        StatusText.Text = $"已导出 {_selectedMessages.Count} 条发言。";
    }

    private async void ExportAgentMessages_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || (sender as FrameworkElement)?.Tag is not long agentId) return;
        var agent = _store.GetAgent(agentId);
        var path = await PickExportPathAsync($"{SafeFileName(DiscussionTitle.Text)}-{SafeFileName(agent?.Name ?? "AI")}");
        if (path is null) return;
        _store.ExportAgent(roomId, agentId, path);
        StatusText.Text = $"已导出 {agent?.Name ?? "AI"} 的发言。";
    }

    private async Task<string?> PickExportPathAsync(string suggestedName)
    {
        var picker = new FileSavePicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        picker.FileTypeChoices.Add("Markdown", [".md"]);
        picker.FileTypeChoices.Add("纯文本", [".txt"]);
        picker.FileTypeChoices.Add("JSON", [".json"]);
        picker.SuggestedFileName = suggestedName;
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async void ConfigureAgent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long id) return;
        await OpenAgentEditorAsync(_roomId, id);
    }

    private void ResetDiscussionAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || (sender as FrameworkElement)?.Tag is not long agentId) return;
        var participant = _store.DiscussionAgents(roomId).FirstOrDefault(item => item.Agent.Id == agentId);
        if (participant is null) return;
        _store.SaveDiscussionAgent(roomId, participant.Agent, false, false, false);
        AiClient.SaveKey(participant.Agent with { KeyReference = $"room-{roomId}-{agentId}" }, "");
        LoadAgents(agentId);
        UpdateView();
        StatusText.Text = "已恢复为默认角色与 AI 设置。";
    }

    private void RemoveDiscussionAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || (sender as FrameworkElement)?.Tag is not long agentId) return;
        _store.RemoveDiscussionAgent(roomId, agentId);
        AiClient.SaveKey(new Agent(agentId, "", "", "", "", "", "", "", "", 0.7, $"room-{roomId}-{agentId}"), "");
        LoadAgents();
        UpdateView();
        StatusText.Text = "角色已从本讨论移除。";
    }

    private async void AddAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null)
        {
            await OpenAgentEditorAsync(null, null);
            return;
        }
        var existing = _store.DiscussionAgents(_roomId.Value).Select(item => item.Agent.Id).ToHashSet();
        var available = _store.Agents().Where(agent => !existing.Contains(agent.Id)).ToList();
        if (available.Count == 0)
        {
            await ShowMessage("角色库已全部加入", "默认角色库中的角色都已加入当前讨论。", "关闭");
            return;
        }
        var picker = new ComboBox { Header = "从默认角色库添加", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var agent in available)
            picker.Items.Add(new ComboBoxItem { Content = $"{agent.Name} · {(string.IsNullOrWhiteSpace(agent.Model) ? "未配置模型" : agent.Model)}", Tag = agent.Id });
        picker.SelectedIndex = 0;
        var dialog = new ContentDialog { Title = "添加讨论角色", Content = picker, PrimaryButtonText = "添加", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || picker.SelectedItem is not ComboBoxItem { Tag: long agentId }) return;
        _store.AddDiscussionAgent(_roomId.Value, agentId);
        LoadAgents(agentId);
        UpdateView();
        StatusText.Text = "角色已加入当前讨论。";
    }

    private void ToggleLeftPane_Click(object sender, RoutedEventArgs e)
    {
        _leftPaneVisible = !_leftPaneVisible;
        ApplyPaneLayout();
    }

    private void ToggleOverview_Click(object sender, RoutedEventArgs e)
    {
        _overviewVisible = !_overviewVisible;
        ApplyPaneLayout();
    }

    private void ApplyPaneLayout(bool animate = false)
    {
        LeftPanel.Visibility = _leftPaneVisible ? Visibility.Visible : Visibility.Collapsed;
        LeftColumn.MinWidth = 0;
        LeftColumn.Width = _leftPaneVisible ? new GridLength(_leftPaneWidth) : new GridLength(0);
        OverviewPanel.Visibility = _overviewVisible ? Visibility.Visible : Visibility.Collapsed;
        OverviewColumn.MinWidth = 0;
        OverviewColumn.Width = _overviewVisible ? new GridLength(_overviewPaneWidth) : new GridLength(0);
        LeftPaneToggle.Content = _leftPaneVisible ? "‹" : "›";
        ToolTipService.SetToolTip(LeftPaneToggle, _leftPaneVisible ? "折叠讨论目录" : "展开讨论目录");
        OverviewPaneToggle.Content = _overviewVisible ? "›" : "‹";
        ToolTipService.SetToolTip(OverviewPaneToggle, _overviewVisible ? "折叠讨论概览" : "展开讨论概览");
        if (animate)
        {
            if (_leftPaneVisible) AnimateIn(LeftPanel);
            if (_overviewVisible) AnimateIn(OverviewPanel);
        }
    }

    private void LeftPaneToggle_Click(object sender, RoutedEventArgs e) { _leftPaneVisible = !_leftPaneVisible; ApplyPaneLayout(true); SavePreferences(); }
    private void OverviewPaneToggle_Click(object sender, RoutedEventArgs e) { _overviewVisible = !_overviewVisible; ApplyPaneLayout(true); SavePreferences(); }

    private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ResizeSplitter splitter || e.OriginalSource is Button) return;
        _draggingSplitter = splitter == LeftSplitter ? 1 : 2;
        _dragStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _dragStartWidth = _draggingSplitter == 1 ? (_leftPaneVisible ? _leftPaneWidth : 0) : (_overviewVisible ? _overviewPaneWidth : 0);
        splitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Splitter_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ResizeSplitter splitter)
        {
            splitter.SetResizeCursor();
            var track = splitter == LeftSplitter ? LeftSplitterTrack : OverviewSplitterTrack;
            track.Width = 3;
            track.Background = ThemeBrush("AccentBrush");
        }
    }

    private void Splitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingSplitter != 0 || sender is not ResizeSplitter splitter) return;
        splitter.ClearResizeCursor();
        var track = splitter == LeftSplitter ? LeftSplitterTrack : OverviewSplitterTrack;
        track.Width = 2;
        track.Background = ThemeBrush("DividerBrush");
    }

    private void Splitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingSplitter == 0) return;
        var delta = e.GetCurrentPoint(RootGrid).Position.X - _dragStartX;
        var otherPaneWidth = _draggingSplitter == 1
            ? (_overviewVisible ? _overviewPaneWidth : 0)
            : (_leftPaneVisible ? _leftPaneWidth : 0);
        var otherSplitterWidth = _draggingSplitter == 1 ? OverviewSplitterColumn.ActualWidth : LeftSplitterColumn.ActualWidth;
        var available = Math.Max(180, RootGrid.ActualWidth - 300 - 18 - otherSplitterWidth - otherPaneWidth);
        if (_draggingSplitter == 1)
        {
            _leftPaneWidth = Math.Clamp(_dragStartWidth + delta, 180, Math.Min(900, available));
        }
        else
        {
            _overviewPaneWidth = Math.Clamp(_dragStartWidth - delta, 180, Math.Min(900, Math.Max(180, available)));
        }
        ApplyPaneLayout();
    }

    private void Splitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ResizeSplitter splitter) splitter.ReleasePointerCapture(e.Pointer);
        _draggingSplitter = 0; SavePreferences();
    }

    private void Splitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = 0;
        if (sender is ResizeSplitter splitter)
        {
            splitter.ClearResizeCursor();
            var track = splitter == LeftSplitter ? LeftSplitterTrack : OverviewSplitterTrack;
            track.Width = 2;
            track.Background = ThemeBrush("DividerBrush");
        }
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var theme = new ComboBox { Header = "主题", HorizontalAlignment = HorizontalAlignment.Stretch };
        theme.Items.Add(new ComboBoxItem { Content = "跟随系统", Tag = "system" });
        theme.Items.Add(new ComboBoxItem { Content = "浅色", Tag = "light" });
        theme.Items.Add(new ComboBoxItem { Content = "深色", Tag = "dark" });
        theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, _theme));
        var fontSize = new Slider { Header = $"聊天字号：{_fontSize}", Minimum = 10, Maximum = 40, Value = _fontSize, StepFrequency = 1 };
        fontSize.ValueChanged += (_, args) => fontSize.Header = $"聊天字号：{(int)args.NewValue}";
        var maxTokens = new NumberBox { Header = "AI 单次输出上限（Token）", Minimum = 256, Maximum = 16000, Value = _maxOutputTokens, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        Border SettingsCard(string title, string detail, UIElement control)
        {
            var content = new StackPanel { Spacing = 9 };
            content.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            content.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = ThemeBrush("NavigationSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            content.Children.Add(control);
            return new Border
            {
                Background = ThemeBrush("CardSurfaceBrush"),
                BorderBrush = ThemeBrush("DividerBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = content
            };
        }
        StackPanel Page(string title, string detail)
        {
            var page = new StackPanel { Spacing = 12, Padding = new Thickness(24, 22, 24, 28) };
            page.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            page.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = ThemeBrush("NavigationSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -8, 0, 2) });
            return page;
        }
        var displayPage = Page("界面与显示", "调整论室的外观和阅读空间。");
        displayPage.Children.Add(SettingsCard("主题外观", "选择应用主题。", theme));
        displayPage.Children.Add(SettingsCard("聊天阅读", "调整发言字号。", fontSize));
        var discussionPage = Page("讨论与 AI", "管理默认角色、模型接入与单次回答范围。");
        var roleSort = new ComboBox { Header = "角色选择顺序", HorizontalAlignment = HorizontalAlignment.Stretch };
        roleSort.Items.Add(new ComboBoxItem { Content = "使用频率优先", Tag = "usage" });
        roleSort.Items.Add(new ComboBoxItem { Content = "手动顺序", Tag = "manual" });
        roleSort.SelectedItem = roleSort.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, _agentSortMode));
        discussionPage.Children.Add(SettingsCard("角色选择顺序", "“使用频率优先”会把发言更多的角色排到点名列表前面。", roleSort));
        var structuredSpeech = new ToggleSwitch { Header = "结构化发言", IsOn = _structuredSpeech };
        discussionPage.Children.Add(SettingsCard("结构化发言", "要求每个 AI 分别说明主张、理由与证据、回应、不确定性和下一步。", structuredSpeech));
        var workspaceFiles = new ToggleSwitch { Header = "工作区资料上下文", IsOn = _readWorkspaceFiles };
        discussionPage.Children.Add(SettingsCard("工作区资料", "开启后，每次 AI 调用会附带当前资料目录中最多 6 个文件的受控摘录；关闭可节省 Token。", workspaceFiles));
        var mineruTier = new ComboBox { Header = "MinerU 文档解析", HorizontalAlignment = HorizontalAlignment.Stretch };
        mineruTier.Items.Add(new ComboBoxItem { Content = "标准解析 (standard，推荐)", Tag = "standard" });
        mineruTier.Items.Add(new ComboBoxItem { Content = "快速预览 (flash，较省资源)", Tag = "flash" });
        mineruTier.SelectedItem = mineruTier.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, _minerUTier));
        discussionPage.Children.Add(SettingsCard("PDF 与扫描件", "标准解析质量更高；快速预览速度更快。程序不会自动切换到远程上传。", mineruTier));
        discussionPage.Children.Add(SettingsCard("回答长度", "提高上限会增加单次模型调用的输出用量。", maxTokens));
        var dataPage = Page("数据管理", "管理本机保存的讨论和备份。");
        var dataActions = new StackPanel { Spacing = 8 };
        dataPage.Children.Add(SettingsCard("维护与恢复", "管理系统回收站、备份、清理和日志。", dataActions));
        var folderLocations = new StackPanel { Spacing = 8 };
        dataPage.Children.Add(SettingsCard(
            "本地文件夹",
            "每个位置都可以单独迁移或打开。迁移会先校验目标目录，数据写入失败时保留原位置。",
            folderLocations));
        var pages = new UIElement[] { displayPage, discussionPage, dataPage };
        var pageHost = new ContentControl { Content = displayPage, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var navButtons = new List<Button>();
        var nav = new StackPanel { Spacing = 5, Padding = new Thickness(12) };
        nav.Children.Add(new TextBlock { Text = "设置", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(8, 8, 8, 12) });
        var labels = new[] { "界面与显示", "讨论与 AI", "数据管理" };
        void SelectPage(int index)
        {
            pageHost.Content = pages[index];
            AnimateIn(pages[index]);
            for (var i = 0; i < navButtons.Count; i++)
            {
                var selected = i == index;
                navButtons[i].Background = selected ? ThemeBrush("SettingsSelectedBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                navButtons[i].BorderBrush = selected ? ThemeBrush("DividerBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                navButtons[i].BorderThickness = new Thickness(selected ? 1 : 0);
                navButtons[i].Foreground = selected ? ThemeBrush("AccentBrush") : ThemeBrush("NavigationTextBrush");
            }
        }
        for (var i = 0; i < labels.Length; i++)
        {
            var index = i;
            var button = new Button { Content = labels[i], HorizontalContentAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0) };
            button.Click += (_, _) => SelectPage(index);
            navButtons.Add(button);
            nav.Children.Add(button);
        }
        var layout = new Grid { ColumnSpacing = 0 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(new Border { Background = ThemeBrush("NavigationPanelBrush"), BorderBrush = ThemeBrush("DividerBrush"), BorderThickness = new Thickness(0, 0, 1, 0), Child = nav });
        var contentSurface = new Border { Background = ThemeBrush("DialogSurfaceBrush"), Child = new ScrollViewer { Content = pageHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        Grid.SetColumn(contentSurface, 1);
        layout.Children.Add(contentSurface);
        SelectPage(0);
        var settingsWindow = new Window { Title = "设置 · 论室" };
        var completion = new TaskCompletionSource<(bool Save, string? Action, bool ManageDefaults)>();
        void Finish(bool save, string? action = null, bool manageDefaults = false)
        {
            if (completion.TrySetResult((save, action, manageDefaults))) settingsWindow.Close();
        }
        settingsWindow.Closed += (_, _) =>
        {
            completion.TrySetResult((false, null, false));
            SavePreferences();
        };
        var manageDefaultsButton = new Button { Content = "管理默认角色与 API", HorizontalAlignment = HorizontalAlignment.Left };
        manageDefaultsButton.Click += (_, _) => Finish(false, manageDefaults: true);
        discussionPage.Children.Add(SettingsCard("默认角色与 API", "这里设置的模型服务会成为新讨论的默认参与者；单个讨论可以覆盖而不影响默认值。", manageDefaultsButton));
        void AddDataAction(string label, string action)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => Finish(false, action);
            dataActions.Children.Add(button);
        }
        void AddFolderLocation(string title, string path, string changeAction, string openAction)
        {
            var info = new StackPanel { Spacing = 3 };
            info.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            info.Children.Add(new TextBlock
            {
                Text = path,
                FontSize = 11,
                Foreground = ThemeBrush("NavigationSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var change = new Button { Content = "更改…", MinHeight = 32, Padding = new Thickness(11, 4, 11, 4) };
            change.Click += (_, _) => Finish(false, changeAction);
            var open = new Button { Content = "打开", MinHeight = 32, Padding = new Thickness(11, 4, 11, 4) };
            open.Click += (_, _) => Finish(false, openAction);
            actions.Children.Add(change);
            actions.Children.Add(open);
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(info);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            folderLocations.Children.Add(new Border
            {
                Padding = new Thickness(12),
                Background = ThemeBrush("NavigationPanelBrush"),
                BorderBrush = ThemeBrush("DividerBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Child = row
            });
        }
        AddDataAction("回收站", "trash");
        AddDataAction("备份与恢复", "backup");
        AddDataAction("清理预览", "cleanup");
        AddDataAction("打开日志文件夹", "logs");
        AddFolderLocation("数据总目录", _store.DataDirectory, "folder-data", "folder-data-open");
        AddFolderLocation("讨论记录目录", _store.DiscussionsDirectory, "folder-discussions", "folder-discussions-open");
        AddFolderLocation("回收站目录", _store.TrashDirectory, "folder-trash", "folder-trash-open");
        AddFolderLocation("备份目录", _store.BackupsDirectory, "folder-backups", "folder-backups-open");

        var footerGrid = new Grid { Padding = new Thickness(18, 12, 18, 14), ColumnSpacing = 8 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var save = new Button { Content = "保存", MinWidth = 96, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        save.Click += (_, _) => Finish(true);
        var cancel = new Button { Content = "取消", MinWidth = 96 };
        cancel.Click += (_, _) => Finish(false);
        Grid.SetColumn(save, 1);
        Grid.SetColumn(cancel, 2);
        footerGrid.Children.Add(save);
        footerGrid.Children.Add(cancel);
        var footer = new Border { Background = ThemeBrush("CardSurfaceBrush"), BorderBrush = ThemeBrush("DividerBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Child = footerGrid };

        var root = new Grid { Background = ThemeBrush("AppCanvasBrush"), MinWidth = 760, MinHeight = 520 };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(layout);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        settingsWindow.Content = root;
        RootGrid.IsHitTestVisible = false;
        settingsWindow.Activate();
        AnimateIn(layout);
        if (settingsWindow.AppWindow.Presenter is OverlappedPresenter settingsPresenter)
        {
            settingsPresenter.IsResizable = true;
            settingsPresenter.IsMaximizable = true;
        }
        var area = DisplayArea.GetFromWindowId(settingsWindow.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var maxWidth = Math.Max(760, area.Width - 48);
        var maxHeight = Math.Max(520, area.Height - 48);
        var width = Math.Min(Math.Max(_settingsWidth, 980), maxWidth);
        var height = Math.Min(Math.Max(_settingsHeight, 700), maxHeight);
        settingsWindow.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            (int)(area.X + Math.Max(0, (area.Width - width) / 2)),
            (int)(area.Y + Math.Max(0, (area.Height - height) / 2)),
            (int)width,
            (int)height));
        settingsWindow.AppWindow.Changed += (_, _) =>
        {
            var size = settingsWindow.AppWindow.Size;
            if (size.Width < 760 || size.Height < 520) return;
            _settingsWidth = size.Width;
            _settingsHeight = size.Height;
        };
        var selection = await completion.Task;
        RootGrid.IsHitTestVisible = true;
        if (!selection.Save)
        {
            if (selection.ManageDefaults)
            {
                var preferred = _store.Agents().FirstOrDefault(agent => !string.IsNullOrWhiteSpace(agent.Model))?.Id;
                await OpenAgentEditorAsync(null, preferred);
                return;
            }
            switch (selection.Action)
            {
                case "trash": Trash_Click(this, new RoutedEventArgs()); break;
                case "backup": BackupMenu_Click(this, new RoutedEventArgs()); break;
                case "cleanup": Cleanup_Click(this, new RoutedEventArgs()); break;
                case "logs": await Windows.System.Launcher.LaunchFolderPathAsync(AppLog.LogDirectory); break;
                case "folder-discussions": await ChangeDiscussionsFolderAsync(); break;
                case "folder-trash": await ChangeTrashFolderAsync(); break;
                case "folder-backups": await ChangeBackupsFolderAsync(); break;
                case "folder-data": DataFolder_Click(this, new RoutedEventArgs()); break;
                case "folder-data-open": await OpenStorageFolderAsync(_store.DataDirectory); break;
                case "folder-discussions-open": await OpenStorageFolderAsync(_store.DiscussionsDirectory); break;
                case "folder-trash-open": await OpenStorageFolderAsync(_store.TrashDirectory); break;
                case "folder-backups-open": await OpenStorageFolderAsync(_store.BackupsDirectory); break;
            }
            return;
        }
        var oldFont = _fontSize;
        var oldTheme = _theme;
        _theme = (theme.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "system";
        _fontSize = (int)fontSize.Value;
        _maxOutputTokens = (int)Math.Clamp(double.IsFinite(maxTokens.Value) ? maxTokens.Value : 1800, 256, 16000);
        _agentSortMode = (roleSort.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "usage";
        _structuredSpeech = structuredSpeech.IsOn;
        _readWorkspaceFiles = workspaceFiles.IsOn;
        _minerUTier = (mineruTier.SelectedItem as ComboBoxItem)?.Tag?.ToString() is "flash" ? "flash" : "standard";
        RootGrid.RequestedTheme = _theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        RefreshParticipants();
        if (oldFont != _fontSize || oldTheme != _theme) DispatcherQueue.TryEnqueue(RenderMessages);
        UpdateWorkspaceSourceIndicator();
        UpdateView();
        SavePreferences();
    }

    private static IEnumerable<string> PreferencePaths => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom", "preferences.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AcademicDebateRoom", "preferences.json")
    };

    private void LoadPreferences()
    {
        foreach (var preferencePath in PreferencePaths.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(preferencePath));
                if (saved is null) continue;
                _theme = saved.Theme; _fontSize = Math.Clamp(saved.FontSize, 10, 40); _maxOutputTokens = Math.Clamp(saved.MaxOutputTokens, 256, 16000);
                _agentSortMode = saved.AgentSortMode is "manual" ? "manual" : "usage";
                _structuredSpeech = saved.StructuredSpeech;
                _readWorkspaceFiles = saved.ReadWorkspaceFiles ?? true;
                _minerUTier = saved.MinerUTier == "flash" ? "flash" : "standard";
                _discussionControlsExpanded = saved.ControlLayoutVersion >= 2 && (saved.DiscussionControlsExpanded ?? false);
                _moreToolsExpanded = false;
                _topicExpanded = saved.TopicExpanded ?? false;
                _summaryExpanded = saved.SummaryExpanded ?? false;
                _lastTurnCount = Math.Clamp(saved.LastTurnCount, 1, 20);
                _composerDeckExpanded = saved.ComposerDeckExpanded ?? false;
                _discussionMode = saved.DiscussionMode is "independent" or "debate" ? saved.DiscussionMode : "roundtable";
                _leftPaneWidth = Math.Clamp(saved.LeftWidth, 180, 900); _overviewPaneWidth = Math.Clamp(saved.OverviewWidth, 180, 900);
                _leftPaneVisible = saved.LeftVisible; _overviewVisible = saved.OverviewVisible;
                _settingsWidth = saved.SettingsWidth > 0 ? Math.Clamp(saved.SettingsWidth, 760, 1800) : 1180;
                _settingsHeight = saved.SettingsHeight > 0 ? Math.Clamp(saved.SettingsHeight, 520, 1200) : 820;
                return;
            }
            catch
            {
            }
        }
    }

    private void SavePreferences()
    {
        var json = JsonSerializer.Serialize(new AppPreferences(
            _theme, _fontSize, _maxOutputTokens, _leftPaneWidth, _overviewPaneWidth,
            _leftPaneVisible, _overviewVisible, _agentSortMode, _structuredSpeech,
            _settingsWidth, _settingsHeight, _readWorkspaceFiles, _minerUTier,
            _discussionControlsExpanded, _moreToolsExpanded, _topicExpanded, 2,
            _summaryExpanded, _lastTurnCount, _composerDeckExpanded, _discussionMode));
        foreach (var path in PreferencePaths)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, json);
                File.Move(temporary, path, true);
            }
            catch
            {
            }
        }
    }

    private static MenuFlyoutItem MenuItem(string text, long id, RoutedEventHandler handler)
    {
        var item = new MenuFlyoutItem { Text = text, Tag = id };
        item.Click += handler;
        return item;
    }

    private void NewActions_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MenuAction("新建讨论", NewDiscussion_Click));
        menu.Items.Add(MenuAction("新建文件夹", AddFolder_Click));
        menu.Items.Add(MenuAction("新建工作区", AddWorkspace_Click));
        if (sender is FrameworkElement element) menu.ShowAt(element);
    }

    private void DiscussionControlsToggle_Click(object sender, RoutedEventArgs e)
    {
        _discussionControlsExpanded = !_discussionControlsExpanded;
        ApplyDiscussionControlLayout();
        UpdateView();
        SavePreferences();
    }

    private void ToolsToggle_Click(object sender, RoutedEventArgs e)
    {
        _moreToolsExpanded = !_moreToolsExpanded;
        ApplyDiscussionControlLayout();
        UpdateView();
        SavePreferences();
    }

    private void TopicToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _topicExpanded = !_topicExpanded;
        ApplyTopicLayout();
        SavePreferences();
    }

    private void ApplyTopicLayout()
    {
        if (TopicText is null || TopicToggleButton is null) return;
        TopicText.MaxLines = _topicExpanded ? 0 : 4;
        TopicText.TextTrimming = _topicExpanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        TopicToggleButton.Content = _topicExpanded ? "收起" : "展开";
        ToolTipService.SetToolTip(TopicToggleButton, _topicExpanded ? "收起当前议题" : "展开完整议题");
    }

    private void SummaryToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _summaryExpanded = !_summaryExpanded;
        ApplySummaryLayout();
        SavePreferences();
    }

    private void ApplySummaryLayout()
    {
        if (SummaryText is null || SummaryToggleButton is null) return;
        SummaryText.MaxLines = _summaryExpanded ? 0 : 4;
        SummaryText.TextTrimming = _summaryExpanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        SummaryToggleButton.Content = _summaryExpanded ? "收起" : "展开";
        ToolTipService.SetToolTip(SummaryToggleButton, _summaryExpanded ? "收起阶段总结" : "展开完整阶段总结");
    }

    private void ComposerDeckCollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _composerDeckExpanded = !_composerDeckExpanded;
        ApplyComposerDeckLayout();
        SavePreferences();
        if (_composerDeckExpanded) DispatcherQueue.TryEnqueue(() => MessageBox.Focus(FocusState.Programmatic));
    }

    private void ApplyComposerDeckLayout()
    {
        if (ComposerDeckBorder is null || ComposerCollapsedBar is null) return;
        ComposerDeckBorder.Visibility = _composerDeckExpanded ? Visibility.Visible : Visibility.Collapsed;
        ComposerCollapsedBar.Visibility = _composerDeckExpanded ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyDiscussionControlLayout()
    {
        if (DiscussionControlsPanel is null || MoreToolsPanel is null) return;
        DiscussionControlsPanel.Visibility = _discussionControlsExpanded ? Visibility.Visible : Visibility.Collapsed;
        DiscussionControlsToggle.Content = _discussionControlsExpanded ? "控制 ▴" : "控制 ▾";
        MoreToolsPanel.Visibility = _moreToolsExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToolsToggle.Content = _moreToolsExpanded ? "工具 ▴" : "工具 ▾";
    }

    private void DiscussionSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        _discussionMode = (ModeBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "roundtable";
        UpdateDiscussionControlSummary();
        if (_preferencesReady) SavePreferences();
    }

    private void SelectDiscussionMode(string mode)
    {
        if (ModeBox is null) return;
        ModeBox.SelectedItem = ModeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, mode)) ?? ModeBox.Items[1];
    }
    private void TurnCountBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        _lastTurnCount = (int)Math.Clamp(double.IsFinite(args.NewValue) ? args.NewValue : 6, 1, 20);
        UpdateDiscussionControlSummary();
        if (_preferencesReady) SavePreferences();
    }

    private void UpdateDiscussionControlSummary()
    {
        if (DiscussionControlSummaryText is null) return;
        var mode = _discussionMode switch { "independent" => "独立作答", "debate" => "正反辩论", _ => "轮流讨论" };
        var length = (LengthBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "标准";
        var turns = double.IsFinite(TurnCountBox?.Value ?? 6) ? (int)(TurnCountBox?.Value ?? 6) : 6;
        DiscussionControlSummaryText.Text = $"{mode} · {length} · {turns} 次";
        if (CollapsedComposerSummary is not null) CollapsedComposerSummary.Text = DiscussionControlSummaryText.Text;
    }

    private void ComposerMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var menu = new MenuFlyout();
        menu.Items.Add(MenuAction("主持人介入…", Intervene_Click));
        menu.Items.Add(MenuAction("记录裁决…", Judge_Click));
        menu.ShowAt(element);
    }

    private async void NewDiscussion_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog { Title = "新建讨论", PrimaryButtonText = "创建", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot };
        var form = new StackPanel { Spacing = 9 };
        var title = new TextBox { Header = "讨论名称", PlaceholderText = "例如：空间更新实验设计" };
        var topic = new TextBox { Header = "研究议题", PlaceholderText = "写下选题、已有想法和想解决的问题", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100 };
        form.Children.Add(title); form.Children.Add(topic); dialog.Content = form;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(topic.Text)) return;
        var folderId = _treeFolderSelected ? _treeFolderId : null;
        var roomId = _store.CreateDiscussion(string.IsNullOrWhiteSpace(title.Text) ? topic.Text.Split('\n')[0][..Math.Min(30, topic.Text.Split('\n')[0].Length)] : title.Text.Trim(), topic.Text.Trim(), _workspaceId, folderId);
        _store.AddMessage(roomId, null, "你", topic.Text.Trim());
        LoadDiscussions(roomId);
        StatusText.Text = "讨论已创建；配置角色后即可开始 AI 讨论。";
    }

    private void Send_Click(object sender, RoutedEventArgs e) => SendMessage();
    private void SendMessage()
    {
        var typed = MessageBox.Text.Trim();
        if (typed.Length == 0 && _quotedMessage is null) return;
        var text = _quotedMessage is { } quoted
            ? $"引用原发言（{quoted.Speaker} · {quoted.Created}）：\n{quoted.Body[..Math.Min(3000, quoted.Body.Length)]}\n\n我的回应：\n{(typed.Length == 0 ? "请针对以上引用内容继续分析。" : typed)}"
            : typed;
        if (_roomId is null)
        {
            var title = typed.Length > 0 ? typed.Split('\n')[0] : "引用讨论";
            var folder = _treeFolderSelected ? _treeFolderId : null;
            var room = _store.CreateDiscussion(title[..Math.Min(30, title.Length)], text, _workspaceId, folder);
            _store.AddMessage(room, null, "你", text);
            MessageBox.Text = ""; ClearQuote(); LoadDiscussions(room); StatusText.Text = "讨论已创建；可点名发言或开始轮流讨论。"; return;
        }
        var roomInfo = _store.GetDiscussion(_roomId.Value)!;
        if (string.IsNullOrWhiteSpace(roomInfo.Topic)) _store.SetTopic(roomInfo.Id, text.Split('\n')[0][..Math.Min(30, text.Split('\n')[0].Length)], text);
        _store.AddMessage(_roomId.Value, null, "你", text); AddMessageCard(_store.RecentMessages(_roomId.Value, 1)[^1]);
        MessageBox.Text = ""; ClearQuote(); StatusText.Text = "主持人发言已保存。"; UpdateView(); ScrollToEnd();
    }

    private async void CallSpeaker_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null || AgentBox.SelectedItem is not ComboBoxItem { Tag: long agentId }) return;
        var agent = ConfiguredAgents().FirstOrDefault(item => item.Id == agentId);
        if (agent is null) return;
        await RunAgentAsync(agent, false);
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null || _busy || _running) return;
        var agents = ConfiguredAgents();
        if (agents.Count == 0) { await ShowMessage("尚无已配置角色", "请打开角色与模型设置，至少配置一个角色。", "确定"); return; }
        if (_discussionMode == "debate" && agents.Count < 2)
        {
            await ShowMessage("辩论至少需要两个角色", "请在右侧角色列表中勾选至少两个已配置的 AI。", "确定");
            return;
        }
        _running = true;
        _turnsLeft = _discussionMode == "independent" ? agents.Count : (int)Math.Clamp(TurnCountBox.Value, 1, 20);
        UpdateView();
        if (_discussionMode == "independent")
        {
            foreach (var agent in agents)
            {
                if (!_running) break;
                if (!await RunAgentAsync(agent, true, "本次为独立作答：所有角色看到相同的研究问题与资料，不要假设你读过其他角色本轮的发言。", true)) break;
                _turnsLeft--;
            }
        }
        else
        {
            var modeInstruction = _discussionMode == "debate"
                ? "本次为正反辩论：明确你的立场，直接回应上一位的最强论点，使用可检验的证据或推理，不攻击角色。"
                : "本次为圆桌轮流讨论：在准确理解上一位观点后补充、修正或反驳。";
            while (_running && _turnsLeft > 0)
            {
                var last = _store.LastAgentId(_roomId.Value);
                var index = last is long previous ? agents.FindIndex(agent => agent.Id == previous) : -1;
                var agent = agents[(index + 1) % agents.Count];
                if (!await RunAgentAsync(agent, true, modeInstruction)) break;
                _turnsLeft--;
                if (_running) await Task.Delay(250);
            }
        }
        _running = false;
        StatusText.Text = _discussionMode == "debate" ? "本轮辩论结束。" : _discussionMode == "independent" ? "独立作答完成。" : "本轮讨论结束。";
        UpdateView();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _running = false;
        if (!_busy) SetAgentActivity(null);
        StatusText.Text = _busy ? "已请求暂停；当前 AI 回复完成后停止。" : "讨论已暂停。";
        UpdateView();
    }

    private async Task<bool> RunAgentAsync(Agent agent, bool countTurn, string? modeInstruction = null, bool isolated = false)
    {
        if (_roomId is null || _busy) return false;
        var roomId = _roomId.Value;
        _busy = true;
        SetAgentActivity(agent.Id);
        StatusText.Text = $"{agent.Name} 正在产出……";
        UpdateView();
        try
        {
            var room = _store.GetDiscussion(roomId)!;
            var history = isolated ? [] : _store.RecentMessages(roomId, 6);
            var length = (LengthBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "标准";
            var latestUser = _store.LatestModeratorMessage(roomId);
            if (length == "标准" && new[] { "详细", "完整方案", "展开说明", "具体步骤" }.Any(latestUser.Contains)) length = "详细";
            var maxTokens = LimitTokens(length == "简短" ? 900 : length == "详细" ? 3200 : 1800);
            var researchDirectory = _store.ResearchDirectoryForRoom(roomId);
            var workspaceResult = !_readWorkspaceFiles
                ? new WorkspaceContextResult("用户已在设置中关闭工作区资料读取。", [])
                : string.IsNullOrWhiteSpace(researchDirectory)
                ? new WorkspaceContextResult("当前工作区尚未设置资料文件夹。", [])
                : await Task.Run(() => ReadWorkspaceContext(researchDirectory, _minerUTier));
            var messages = BuildMessages(room, agent, history, _store.Memory(roomId), workspaceResult.Text, length, modeInstruction);
            var reply = await AiClient.CompleteAsync(agent, messages, maxTokens);
            RecordEvidenceStream(roomId, agent.Name, reply.Text);
            _store.AddUsage(roomId, agent.Id, "讨论", reply.InputTokens, reply.OutputTokens);
            var sourceSummary = string.Join('\n', workspaceResult.Files);
            _store.AddMessage(roomId, agent.Id, agent.Name, reply.Text, sourceSummary);
            if (_roomId == roomId) { AddMessageCard(_store.RecentMessages(roomId, 1)[^1]); ScrollToEnd(); }
            if (_roomId == roomId) RoundSourcesText.Text = workspaceResult.Files.Count == 0 ? "本轮未读取资料文件" : string.Join("、", workspaceResult.Files);
            if (countTurn) _aiSinceSummary++;
            _busy = false;
            SetAgentActivity(null);
            if (_aiSinceSummary >= 4 || (countTurn && _running && _turnsLeft <= 1)) await UpdateSummaryAsync(agent, roomId);
            StatusText.Text = $"{agent.Name} 已回复。";
            UpdateView();
            return true;
        }
        catch (Exception error)
        {
            _busy = false; _running = false;
            SetAgentActivity(null);
            StatusText.Text = "请求失败；讨论已暂停。"; UpdateView();
            await ShowMessage("AI 请求失败", error.Message, "关闭");
            return false;
        }
    }

    private List<(string Role, string Content)> BuildMessages(Discussion room, Agent agent, List<DebateMessage> history, DebateMemory memory, string workspaceContext, string length, string? modeInstruction)
    {
        var style = room.Style switch { "浪漫" => "大胆联想并明确标注猜想，不要把想象说成证据。", "启发" => "积极探索新方向，语气友好。", "辩驳" => "针对关键论点提出最强反例，批评观点不攻击人。", "严谨" => "优先检查定义、证据和推理边界。", _ => "直接、尊重地讨论优点与缺点。" };
        var rigor = room.Rigor switch { "探索" => "新想法须标明为猜想。", "严格" => "检查概念、操作化、证据和替代解释；不编造文献。", _ => "区分事实、推断和待核查问题。" };
        var intensity = room.Intensity < 34 ? "保持温和合作，先理解再补充。" : room.Intensity > 66 ? "主动挑战假设并寻找强反例。" : "平衡讨论优缺点和替代方案。";
        var lengthInstruction = length == "详细" ? "充分展开推理、可执行步骤、变量、分析、替代解释和限制，约1200到2000字。" : length == "简短" ? "用约300字回应最关键的问题。" : "充分解释论证和具体做法，通常600到1000字；用户明确要求详细时遵从。";
        var structuredInstruction = _structuredSpeech
            ? """
              严格使用以下 Markdown 结构，标题保持原样：
              ## 核心主张
              用一到三句话给出本轮主要主张。
              ## 理由与证据
              使用项目符号逐条说明，并给每条标注以下类型之一：[材料证据]、[模型推断]、[待核查]。
              只有用户提供或明确可见的材料才能标为[材料证据]；不得编造文献、页码、统计结果或数据。
              ## 与上一位的回应
              先准确概括你要回应的观点，再说明同意、反对或修正了什么。
              ## 不确定性
              列出最可能出错之处、替代解释和需要补充的证据。
              ## 下一步
              给出1到3个可执行的验证、实验或决策步骤。
              """
            : "";
        var expertise = string.IsNullOrWhiteSpace(agent.Expertise) ? "" : $"专长领域：{agent.Expertise}。";
        var roleInstructions = string.IsNullOrWhiteSpace(agent.Instructions) ? "" : $"长期角色指令：{agent.Instructions}";
        var responseRule = history.Count == 0
            ? "直接回答研究者的问题，不假设自己读过其他角色本轮的回答。"
            : "针对上一位的具体观点回应，不重复背景。";
        var system = $"你是学术讨论中的{agent.Name}。职责：{agent.Role}。{expertise}{roleInstructions} 风格：{style} {rigor} {intensity} {room.CustomStyle} {responseRule} 不要虚构文献、结果或数据。{lengthInstruction}\n{modeInstruction}\n\n{structuredInstruction}";
        var context = $"""
            研究议题：{room.Topic[..Math.Min(8000, room.Topic.Length)]}

            主持人裁决：{room.Verdict}

            # 研究简报
            {(string.IsNullOrWhiteSpace(memory.Brief) ? "尚无研究简报。" : memory.Brief[..Math.Min(4500, memory.Brief.Length)])}

            # 证据与假设
            {(string.IsNullOrWhiteSpace(memory.Evidence) ? "尚无证据账本。" : memory.Evidence[..Math.Min(4500, memory.Evidence.Length)])}

            # 开放问题
            {(string.IsNullOrWhiteSpace(memory.OpenQuestions) ? "尚无开放问题。" : memory.OpenQuestions[..Math.Min(3000, memory.OpenQuestions.Length)])}

            # 上一轮压缩记录
            {(string.IsNullOrWhiteSpace(memory.Round) ? "尚无上一轮记录。" : memory.Round[..Math.Min(2500, memory.Round.Length)])}

            # 工作区资料摘录
            {workspaceContext}
            """;
        var recent = new List<string>(); var remaining = 12000;
        foreach (var msg in history.TakeLast(6).Reverse())
        {
            var cap = msg.AgentId is null ? 8000 : 2400;
            var excerpt = msg.Body[..Math.Min(Math.Min(cap, remaining), msg.Body.Length)];
            recent.Add($"{msg.Speaker}：{excerpt}"); remaining -= excerpt.Length;
            if (remaining <= 0) break;
        }
        recent.Reverse();
        return [("system", system), ("user", context + "\n\n最近发言：\n" + string.Join("\n\n", recent) + "\n\n请接着讨论。")];
    }

    private void RecordEvidenceStream(long roomId, string speaker, string reply)
    {
        var section = Regex.Match(reply, @"(?ims)^##\s*理由与证据\s*$\r?\n(.*?)(?=^##\s|\z)");
        var content = section.Success ? section.Groups[1].Value.Trim() : reply[..Math.Min(1800, reply.Length)];
        _store.AppendEvidenceStream(roomId, speaker, content);
    }

    private async Task UpdateSummaryAsync(Agent agent, long roomId)
    {
        var addedMessages = _store.UnsummarizedMessages(roomId, 24);
        if (addedMessages.Count == 0) return;
        _busy = true;
        SetAgentActivity(agent.Id);
        StatusText.Text = "正在压缩分层讨论记忆……";
        UpdateView();
        try
        {
            var room = _store.GetDiscussion(roomId)!;
            var previous = _store.Memory(roomId);
            var added = addedMessages.Select(message => $"{message.Speaker}：{message.Body[..Math.Min(message.Body.Length, 2200)]}");
            var prompt = $"""
                将新增讨论压缩成可被其他 AI 直接复用的分层记忆。只输出下列 Markdown 结构，标题必须保持原样，不要输出其他说明：

                # 研究简报
                用不超过800字说明研究目标、当前最优方案、已确认事项和主要分歧。
                # 本轮记录
                用不超过400字记录本轮新增观点和各方立场。
                # 证据与假设
                ## 材料证据
                - 只列用户提供材料中可直接支持的事实；没有就写“暂无”。
                ## 模型推断
                - 列出基于推理但尚未直接验证的判断。
                ## 待核查
                - 列出需要文献、数据或实验验证的内容。
                # 开放问题
                - 列出按优先级排序的未解决问题和下一步。

                不要编造文献、页码、统计值或实验结果。保留已有记忆中的有效内容，删除重复和已裁决内容。

                议题：{room.Topic}
                原研究简报：
                {previous.Brief}
                原证据账本：
                {previous.Evidence}
                原开放问题：
                {previous.OpenQuestions}
                新增讨论：
                {string.Join("\n\n", added)}
                """;
            var reply = await AiClient.CompleteAsync(agent, [("system", "你是严谨的学术讨论记忆整理员，只输出规定结构的 Markdown。"), ("user", prompt)], LimitTokens(1800));
            var memory = ParseMemory(reply.Text, previous);
            _store.AddUsage(roomId, agent.Id, "分层记忆", reply.InputTokens, reply.OutputTokens);
            _store.SaveMemory(roomId, memory);
            _aiSinceSummary = 0;
            if (_roomId == roomId) SummaryText.Text = memory.Brief;
        }
        catch (Exception error) { StatusText.Text = $"总结更新失败：{error.Message}"; }
        finally { _busy = false; SetAgentActivity(null); UpdateView(); }
    }

    private static DebateMemory ParseMemory(string markdown, DebateMemory previous)
    {
        string Section(string title)
        {
            var match = Regex.Match(
                markdown,
                $@"(?ims)^#{{1,3}}\s*{Regex.Escape(title)}\s*$\r?\n(.*?)(?=^#{{1,3}}\s*(?:研究简报|本轮记录|证据与假设|开放问题)\s*$|\z)");
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }
        var brief = Section("研究简报");
        var round = Section("本轮记录");
        var evidence = Section("证据与假设");
        var open = Section("开放问题");
        if (string.IsNullOrWhiteSpace(brief) && string.IsNullOrWhiteSpace(round) && string.IsNullOrWhiteSpace(evidence) && string.IsNullOrWhiteSpace(open))
            brief = markdown.Trim();
        return new DebateMemory(
            string.IsNullOrWhiteSpace(brief) ? previous.Brief : brief,
            string.IsNullOrWhiteSpace(round) ? previous.Round : round,
            string.IsNullOrWhiteSpace(evidence) ? previous.Evidence : evidence,
            string.IsNullOrWhiteSpace(open) ? previous.OpenQuestions : open);
    }

    private async void Agents_Click(object sender, RoutedEventArgs e)
    {
        var selectedAgentId = (AgentBox.SelectedItem as ComboBoxItem)?.Tag as long?;
        await OpenAgentEditorAsync(_roomId, selectedAgentId);
    }

    private async Task OpenAgentEditorAsync(long? roomId, long? selectedAgentId)
    {
        try
        {
            await OpenAgentEditorCoreAsync(roomId, selectedAgentId);
        }
        catch (Exception error)
        {
            AppLog.Error($"Agent editor failed; room={roomId?.ToString() ?? "default"}; agent={selectedAgentId?.ToString() ?? "none"}", error);
            try
            {
                await ShowMessage("角色设置无法完成", $"程序已阻止本次操作导致闪退。\n{error.Message}\n\n日志：{AppLog.LogDirectory}", "关闭");
            }
            catch
            {
            }
        }
    }

    private async Task OpenAgentEditorCoreAsync(long? roomId, long? selectedAgentId)
    {
        var entries = roomId is long currentRoom
            ? _store.DiscussionAgents(currentRoom)
            : _store.Agents().Select(agent => new DiscussionAgent(agent, false, false, false)).ToList();
        var agents = entries.Select(item => item.Agent).ToList();
        if (roomId is not null && agents.Count == 0)
        {
            await ShowMessage("本讨论尚无角色", "先从默认角色库添加一个角色。", "关闭");
            return;
        }
        var addMode = roomId is null && selectedAgentId is null && agents.Count == 0;
        var choices = agents.Select(agent => $"{agent.Name} · {(string.IsNullOrWhiteSpace(agent.Model) ? "未配置模型" : agent.Model)}").ToList();
        if (roomId is null) choices.Add("＋ 新增角色");
        var initialAgentIndex = agents.FindIndex(agent => agent.Id == selectedAgentId);
        if (addMode) initialAgentIndex = agents.Count;
        else if (initialAgentIndex < 0 && agents.Count > 0) initialAgentIndex = 0;
        var choose = new ComboBox { ItemsSource = choices, SelectedIndex = initialAgentIndex, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = new ContentDialog { Title = roomId is null ? "默认角色与 AI" : "本讨论的角色与 AI", PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot };
        var template = new ComboBox { Header = "角色模板", HorizontalAlignment = HorizontalAlignment.Stretch };
        template.Items.Add(new ComboBoxItem { Content = "自定义 / 当前角色", Tag = null });
        foreach (var preset in AgentCatalog.Presets)
            template.Items.Add(new ComboBoxItem { Content = $"{preset.Name} · {preset.Expertise}", Tag = preset });
        var name = new TextBox { Header = "角色昵称" };
        var role = new TextBox { Header = "角色职责", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        var expertise = new TextBox { Header = "专长领域", PlaceholderText = "例如：实验设计、因果推断、心理测量" };
        var instructions = new TextBox { Header = "长期角色指令", PlaceholderText = "例如：每个方案都说明样本量、对照条件和替代解释", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110 };
        ScrollViewer.SetVerticalScrollBarVisibility(instructions, ScrollBarVisibility.Auto);
        var temperatureLabel = new TextBlock { FontSize = 12, Foreground = ThemeBrush("NavigationSecondaryBrush"), TextWrapping = TextWrapping.Wrap };
        var temperature = new Slider { Header = "表达发散度", Minimum = 0, Maximum = 1.5, StepFrequency = 0.1, Value = 0.7 };
        void RefreshTemperatureLabel() => temperatureLabel.Text = $"当前 {temperature.Value:0.0}：数值越高越鼓励联想和不同表达；严谨核验建议 0.2–0.5。";
        temperature.ValueChanged += (_, _) => RefreshTemperatureLabel();
        RefreshTemperatureLabel();
        var service = new ComboBox { Header = "模型服务预设", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in new[]
        {
            ("自定义地址", ""),
            ("OpenAI", "https://api.openai.com/v1"),
            ("DeepSeek", "https://api.deepseek.com/v1"),
            ("通义千问兼容模式", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            ("Moonshot / Kimi", "https://api.moonshot.cn/v1"),
            ("智谱 BigModel", "https://open.bigmodel.cn/api/paas/v4"),
            ("SiliconFlow", "https://api.siliconflow.cn/v1"),
            ("OpenRouter", "https://openrouter.ai/api/v1")
        }) service.Items.Add(new ComboBoxItem { Content = option.Item1, Tag = option.Item2 });
        var endpoint = new TextBox { Header = "API 地址", PlaceholderText = "https://api.openai.com/v1" };
        var model = new TextBox { Header = "模型 ID", PlaceholderText = "填写服务商提供的准确模型名称" };
        var key = new PasswordBox { Header = "API 密钥（留空保留已存密钥）" };
        var avatar = new TextBox { Header = "头像标记", PlaceholderText = "输入 1-2 个字母、汉字或符号", MaxLength = 4 };
        var color = new ComboBox { Header = "头像颜色", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in new[] { ("海绿", "#287a78"), ("石板", "#586a65"), ("蓝色", "#3b6ea5"), ("紫罗兰", "#7656a5"), ("珊瑚", "#b85c50"), ("金黄", "#a9781c"), ("玫瑰", "#9b4f63"), ("松绿", "#387268") })
            color.Items.Add(new ComboBoxItem { Content = option.Item1, Tag = option.Item2 });
        var add = new Button { Content = "新增角色", HorizontalAlignment = HorizontalAlignment.Left };
        var moveUp = new Button { Content = "↑", Width = 38, MinWidth = 38 };
        var moveDown = new Button { Content = "↓", Width = 38, MinWidth = 38 };
        var reorderOffset = 0;
        ToolTipService.SetToolTip(moveUp, "在默认顺序中上移");
        ToolTipService.SetToolTip(moveDown, "在默认顺序中下移");
        var orderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        orderRow.Children.Add(moveUp);
        orderRow.Children.Add(moveDown);
        var roomProfileOverride = new ToggleSwitch { Header = "为本讨论单独设置角色行为", IsOn = false, Visibility = roomId is null ? Visibility.Collapsed : Visibility.Visible };
        var roomConnectionOverride = new ToggleSwitch { Header = "为本讨论单独设置模型连接", IsOn = false, Visibility = roomId is null ? Visibility.Collapsed : Visibility.Visible };
        var roomKey = new CheckBox { Content = "为此讨论单独保存 API 密钥", IsChecked = false, Visibility = roomId is null ? Visibility.Collapsed : Visibility.Visible };
        var validationText = new TextBlock { FontSize = 12, Foreground = ThemeBrush("CoralBrush"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var connectionStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var testConnection = new Button { Content = "测试连接", HorizontalAlignment = HorizontalAlignment.Left };
        var identityRow = new Grid { ColumnSpacing = 8 };
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identityRow.Children.Add(avatar);
        Grid.SetColumn(color, 1);
        identityRow.Children.Add(color);
        TextBlock Section(string text) => new() { Text = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
        var profilePanel = new StackPanel { Spacing = 8 };
        profilePanel.Children.Add(template);
        profilePanel.Children.Add(name);
        profilePanel.Children.Add(role);
        profilePanel.Children.Add(expertise);
        profilePanel.Children.Add(instructions);
        profilePanel.Children.Add(temperature);
        profilePanel.Children.Add(temperatureLabel);
        profilePanel.Children.Add(identityRow);
        var modelPanel = new StackPanel { Spacing = 8 };
        modelPanel.Children.Add(service);
        modelPanel.Children.Add(endpoint);
        modelPanel.Children.Add(model);
        modelPanel.Children.Add(key);
        if (roomId is not null) modelPanel.Children.Add(roomKey);
        modelPanel.Children.Add(testConnection);
        modelPanel.Children.Add(connectionStatus);
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(validationText);
        form.Children.Add(choose);
        if (roomId is null) form.Children.Add(orderRow);
        form.Children.Add(roomProfileOverride);
        form.Children.Add(Section("角色行为"));
        form.Children.Add(profilePanel);
        form.Children.Add(roomConnectionOverride);
        form.Children.Add(Section("模型连接"));
        form.Children.Add(modelPanel);
        if (roomId is null) form.Children.Add(add);
        DiscussionAgent? currentBinding = initialAgentIndex >= 0 && initialAgentIndex < entries.Count ? entries[initialAgentIndex] : null;
        Agent? current = currentBinding?.Agent;
        void RefreshScope()
        {
            profilePanel.IsHitTestVisible = roomId is null || roomProfileOverride.IsOn;
            profilePanel.Opacity = roomId is null || roomProfileOverride.IsOn ? 1 : 0.62;
            modelPanel.IsHitTestVisible = roomId is null || roomConnectionOverride.IsOn;
            modelPanel.Opacity = roomId is null || roomConnectionOverride.IsOn ? 1 : 0.62;
            roomKey.IsEnabled = roomId is not null && roomConnectionOverride.IsOn;
            key.IsEnabled = roomId is null || roomConnectionOverride.IsOn;
            key.PlaceholderText = roomId is null
                ? current is not null && !string.IsNullOrWhiteSpace(AiClient.ReadKey(current.Id)) ? "密钥已加密保存，留空保留" : "输入 API 密钥"
                : !roomConnectionOverride.IsOn
                    ? "继承默认模型连接与密钥"
                    : roomKey.IsChecked == true && current is not null && !string.IsNullOrWhiteSpace(AiClient.ReadKey(current)) ? "讨论专属密钥已保存，留空保留"
                    : current is not null && !string.IsNullOrWhiteSpace(AiClient.ReadKey(current.Id)) ? "留空继承默认密钥" : "输入本次讨论的 API 密钥";
        }
        void Populate(DiscussionAgent? selected)
        {
            currentBinding = selected;
            current = selected?.Agent;
            template.SelectedIndex = 0;
            name.Text = current?.Name ?? "";
            role.Text = current?.Role ?? "";
            expertise.Text = current?.Expertise ?? "";
            instructions.Text = current?.Instructions ?? "";
            temperature.Value = current?.Temperature ?? 0.7;
            avatar.Text = current?.Avatar ?? "";
            endpoint.Text = current?.Endpoint ?? "";
            model.Text = current?.Model ?? "";
            key.Password = "";
            color.SelectedItem = color.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current?.Color)) ?? color.Items[0];
            service.SelectedItem = service.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current?.Endpoint)) ?? service.Items[0];
            roomProfileOverride.IsOn = selected?.ProfileOverride ?? false;
            roomConnectionOverride.IsOn = selected?.ConnectionOverride ?? false;
            roomKey.IsChecked = selected?.UseRoomKey ?? false;
            RefreshScope();
        }
        template.SelectionChanged += (_, _) =>
        {
            if ((template.SelectedItem as ComboBoxItem)?.Tag is not AgentPreset preset) return;
            if (roomId is not null) roomProfileOverride.IsOn = true;
            name.Text = preset.Name;
            role.Text = preset.Role;
            expertise.Text = preset.Expertise;
            instructions.Text = preset.Instructions;
            temperature.Value = preset.Temperature;
            avatar.Text = preset.Avatar;
            color.SelectedItem = color.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, preset.Color)) ?? color.Items[0];
        };
        service.SelectionChanged += (_, _) =>
        {
            if ((service.SelectedItem as ComboBoxItem)?.Tag is string address && !string.IsNullOrWhiteSpace(address)) endpoint.Text = address;
        };
        roomProfileOverride.Toggled += (_, _) => RefreshScope();
        roomConnectionOverride.Toggled += (_, _) => RefreshScope();
        roomKey.Checked += (_, _) => RefreshScope();
        roomKey.Unchecked += (_, _) => RefreshScope();
        choose.SelectionChanged += (_, _) => { var index = choose.SelectedIndex; Populate(index >= 0 && index < entries.Count ? entries[index] : null); };
        add.Click += (_, _) => { choose.SelectedIndex = choices.Count - 1; Populate(null); };
        moveUp.Click += (_, _) => { if (roomId is null && current is not null) { reorderOffset = -1; dialog.Hide(); } };
        moveDown.Click += (_, _) => { if (roomId is null && current is not null) { reorderOffset = 1; dialog.Hide(); } };
        Populate(currentBinding);
        dialog.Content = new ScrollViewer { Content = form, MaxHeight = 570, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Agent Snapshot(long id) => new(
            id,
            name.Text.Trim(),
            role.Text.Trim(),
            model.Text.Trim(),
            endpoint.Text.Trim(),
            (color.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "#287a78",
            avatar.Text.Trim(),
            expertise.Text.Trim(),
            instructions.Text.Trim(),
            Math.Clamp(temperature.Value, 0, 1.5),
            roomId is long room && roomKey.IsChecked == true && roomConnectionOverride.IsOn ? $"room-{room}-{id}" : "");
        testConnection.Click += async (_, _) =>
        {
            testConnection.IsEnabled = false;
            connectionStatus.Visibility = Visibility.Visible;
            connectionStatus.Foreground = ThemeBrush("NavigationSecondaryBrush");
            connectionStatus.Text = "正在测试模型服务连接……";
            try
            {
                var probe = Snapshot(current?.Id ?? 0);
                if (probe.Id == 0) probe = probe with { Id = -1 };
                var keyValue = key.Password.Length > 0 ? key.Password : probe.Id > 0 ? AiClient.ReadKey(probe) : "";
                var models = await AiClient.ModelsAsync(probe.Endpoint, keyValue);
                connectionStatus.Foreground = ThemeBrush("AccentBrush");
                connectionStatus.Text = $"连接成功，服务返回 {models.Count} 个可用模型。";
            }
            catch (Exception error)
            {
                AppLog.Warning($"Agent connection test failed; {error.Message}");
                connectionStatus.Foreground = ThemeBrush("CoralBrush");
                connectionStatus.Text = $"连接失败：{error.Message}";
            }
            finally
            {
                testConnection.IsEnabled = true;
            }
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(role.Text))
            {
                validationText.Visibility = Visibility.Collapsed;
                return;
            }
            args.Cancel = true;
            validationText.Text = "请先填写角色昵称和职责。";
            validationText.Visibility = Visibility.Visible;
            if (string.IsNullOrWhiteSpace(name.Text)) name.Focus(FocusState.Programmatic);
            else role.Focus(FocusState.Programmatic);
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            if (result == ContentDialogResult.None && reorderOffset != 0 && current is not null)
            {
                var movedId = current.Id;
                try
                {
                    AppLog.Info($"MoveAgent requested; agent={movedId}; offset={reorderOffset}");
                    _store.MoveAgent(movedId, reorderOffset);
                    AppLog.Info($"MoveAgent completed; agent={movedId}");
                }
                catch (Exception error)
                {
                    AppLog.Error($"MoveAgent failed; agent={movedId}; offset={reorderOffset}", error);
                    await ShowMessage("角色排序失败", $"更改顺序时发生错误。\n日志位于：\n{AppLog.LogDirectory}", "关闭");
                    return;
                }
                await Task.Yield();
                await OpenAgentEditorAsync(null, movedId);
            }
            return;
        }
        var savedAgent = Snapshot(current?.Id ?? 0);
        if (roomId is long room)
        {
            var useRoomKey = roomConnectionOverride.IsOn && roomKey.IsChecked == true;
            var roomKeyAgent = savedAgent with { KeyReference = $"room-{room}-{savedAgent.Id}" };
            _store.SaveDiscussionAgent(room, savedAgent, roomProfileOverride.IsOn, roomConnectionOverride.IsOn, useRoomKey);
            if (!useRoomKey) AiClient.SaveKey(roomKeyAgent, "");
            else if (!string.IsNullOrWhiteSpace(key.Password)) AiClient.SaveKey(roomKeyAgent, key.Password);
            LoadAgents(savedAgent.Id);
            UpdateView();
            StatusText.Text = "本讨论的角色与 AI 设置已保存。";
        }
        else
        {
            var savedId = _store.SaveAgent(savedAgent);
            if (!string.IsNullOrWhiteSpace(key.Password)) AiClient.SaveKey(savedAgent with { Id = savedId, KeyReference = "" }, key.Password);
            LoadAgents(savedId);
            UpdateView();
            StatusText.Text = "默认角色设置已保存。";
        }
    }

    private async void AddWorkspace_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { PlaceholderText = "工作区名称" };
        var dialog = new ContentDialog { Title = "新建工作区", Content = input, PrimaryButtonText = "创建", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        await Task.Yield();
        var path = await PickFolderAsync("选择工作区资料文件夹");
        if (path is null) return;
        _workspaceId = _store.CreateWorkspace(input.Text.Trim(), path);
        _treeFolderSelected = false; _treeFolderId = null;
        _expandedTreeNodes.Add($"workspace:{_workspaceId}");
        _roomId = null;
        LoadDiscussions();
        SelectTreeNodeByKey($"workspace:{_workspaceId}");
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { PlaceholderText = "文件夹名称" };
        var dialog = new ContentDialog { Title = "新建讨论文件夹", Content = input, PrimaryButtonText = "创建", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        try
        {
            var folderName = input.Text.Trim();
            if (_store.Folders(_workspaceId).Any(folder => string.Equals(folder.Name, folderName, StringComparison.CurrentCultureIgnoreCase)))
            {
                await ShowMessage("文件夹已存在", $"工作区中已经有名为“{folderName}”的文件夹，请使用其他名称。", "关闭");
                return;
            }
            await Task.Yield();
            var path = await PickFolderAsync("选择文件夹资料目录");
            if (path is null) return;
            var id = _store.CreateFolder(_workspaceId, folderName, path);
            _expandedTreeNodes.Add($"workspace:{_workspaceId}");
            _expandedTreeNodes.Add($"folder:{id}");
            LoadDiscussions();
            SelectTreeNodeByKey($"folder:{id}");
        }
        catch (Exception error) { await ShowMessage("创建失败", error.Message, "关闭"); }
    }

    private async void MoveRoom_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) return;
        await MoveRoomAsync(_roomId.Value);
    }

    private async Task MoveRoomAsync(long roomId)
    {
        var room = _store.GetDiscussion(roomId);
        if (room is null) return;
        var folders = _store.Folders(room.WorkspaceId);
        var options = new List<(string Name, long? Id)> { ("未分类", null) }; options.AddRange(folders.Select(folder => (folder.Name, (long?)folder.Id)));
        var picker = new ComboBox { ItemsSource = options.Select(option => option.Name), SelectedIndex = Math.Max(0, options.FindIndex(option => option.Id == room.FolderId)) };
        var dialog = new ContentDialog { Title = "移动讨论", Content = picker, PrimaryButtonText = "移动", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var folder = options[picker.SelectedIndex]; _store.MoveRoom(roomId, folder.Id);
        if (_roomId == roomId)
        {
            _treeFolderId = folder.Id; _treeFolderSelected = true;
            var workspace = _store.GetDiscussion(roomId)?.WorkspaceId ?? _workspaceId;
            _expandedTreeNodes.Add($"workspace:{workspace}");
            if (folder.Id is long folderId) _expandedTreeNodes.Add($"folder:{folderId}");
            LoadDiscussions(roomId);
        }
        else LoadDiscussions();
        StatusText.Text = "讨论已移动。";
    }

    private async void Branch_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is long roomId && (sender as FrameworkElement)?.Tag is long messageId) await CreateBranchAsync(roomId, messageId);
    }

    private async Task CreateBranchAsync(long roomId, long messageId)
    {
        var room = _store.GetDiscussion(roomId);
        if (room is null) return;
        var input = new TextBox { Text = $"{room.Title} · 分支" };
        var dialog = new ContentDialog { Title = "从此处分支", Content = input, PrimaryButtonText = "创建分支", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        var id = _store.Branch(roomId, messageId, input.Text.Trim());
        AiClient.CopyRoomKeys(roomId, id);
        LoadDiscussions(id);
        StatusText.Text = "分支已创建，角色与讨论专属密钥设置已复制，主线记录保持不变。";
    }

    private async void BranchMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is long roomId && (sender as FrameworkElement)?.Tag is long messageId) await CreateBranchAsync(roomId, messageId);
    }

    private async void RenameDiscussion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long roomId || _store.GetDiscussion(roomId) is not { } room) return;
        var input = new TextBox { Text = room.Title, MaxLength = 120 };
        var dialog = new ContentDialog { Title = "重命名讨论", Content = input, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        _store.SetTopic(roomId, input.Text.Trim(), room.Topic);
        LoadDiscussions(_roomId == roomId ? roomId : null);
        StatusText.Text = "讨论名称已更新。";
    }

    private async void MoveDiscussion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is long roomId) await MoveRoomAsync(roomId);
    }

    private async void OpenDiscussionFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long roomId) return;
        var path = _store.RoomDirectory(roomId);
        Directory.CreateDirectory(path);
        await Windows.System.Launcher.LaunchFolderPathAsync(path);
    }

    private async void ExportDiscussion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not long roomId) return;
        var room = _store.GetDiscussion(roomId);
        if (room is null) return;
        var path = await PickExportPathAsync(SafeFileName(room.Title));
        if (path is null) return;
        _store.Export(roomId, path);
        StatusText.Text = $"已导出到：{path}";
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string content) return;
        var package = new DataPackage(); package.SetText(content); Clipboard.SetContent(package);
        StatusText.Text = "发言已复制。";
    }

    private void QuoteMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DebateMessage message) return;
        _quotedMessage = message;
        var excerpt = message.Body.Replace('\n', ' ').Trim();
        QuotedMessageText.Text = $"{message.Speaker} · {message.Created}\n{excerpt[..Math.Min(220, excerpt.Length)]}";
        QuoteBar.Visibility = Visibility.Visible;
        _composerDeckExpanded = true;
        ApplyComposerDeckLayout();
        SavePreferences();
        DispatcherQueue.TryEnqueue(() => MessageBox.Focus(FocusState.Programmatic));
    }

    private void ClearQuote_Click(object sender, RoutedEventArgs e) => ClearQuote();

    private void ClearQuote()
    {
        _quotedMessage = null;
        if (QuoteBar is not null) QuoteBar.Visibility = Visibility.Collapsed;
        if (QuotedMessageText is not null) QuotedMessageText.Text = "";
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) return;
        var path = await PickExportPathAsync(SafeFileName(DiscussionTitle.Text)); if (path is null) return;
        _store.Export(_roomId.Value, path); StatusText.Text = $"已导出到：{path}";
    }

    private async void ExportMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || sender is not Button { Tag: long messageId }) return;
        await ExportMessageAsync(roomId, messageId);
    }

    private async void ExportMessageMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is long roomId && (sender as FrameworkElement)?.Tag is long messageId) await ExportMessageAsync(roomId, messageId);
    }

    private async Task ExportMessageAsync(long roomId, long messageId)
    {
        var path = await PickExportPathAsync($"{SafeFileName(DiscussionTitle.Text)}-{messageId}");
        if (path is null) return;
        _store.Export(roomId, path, messageId);
        StatusText.Text = $"已导出单条发言：{path}";
    }

    private async void Style_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) return;
        var room = _store.GetDiscussion(_roomId.Value)!;
        var style = new ComboBox { ItemsSource = new[] { "浪漫", "启发", "默认", "辩驳", "严谨" }, SelectedItem = room.Style, Header = "表达风格" };
        var rigor = new ComboBox { ItemsSource = new[] { "探索", "常规", "严格" }, SelectedItem = room.Rigor, Header = "审查严格度" };
        var intensity = new Slider { Minimum = 0, Maximum = 100, Value = room.Intensity, Header = "讨论强度" };
        var custom = new TextBox { Text = room.CustomStyle, Header = "专属指引", PlaceholderText = "为本讨论补充角色行为要求", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var stack = new StackPanel { Spacing = 8 }; stack.Children.Add(style); stack.Children.Add(rigor); stack.Children.Add(intensity); stack.Children.Add(custom);
        var dialog = new ContentDialog { Title = "讨论风格", Content = stack, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _store.SetStyle(room.Id, style.SelectedItem?.ToString() ?? "默认", rigor.SelectedItem?.ToString() ?? "常规", (int)intensity.Value, custom.Text[..Math.Min(1000, custom.Text.Length)]);
        DiscussionMeta.Text = $"{style.SelectedItem}表达 · {rigor.SelectedItem}审查 · 强度 {(int)intensity.Value}% · 本机保存";
    }

    private async void Judge_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) return;
        var roomId = _roomId.Value;
        var input = new TextBox { Text = _store.GetDiscussion(roomId)?.Verdict ?? "", PlaceholderText = "记录判断依据和下一步", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100 };
        var dialog = new ContentDialog { Title = "主持人裁决", Content = input, PrimaryButtonText = "保存裁决", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var verdict = input.Text.Trim();
        if (verdict.Length == 0) { await ShowMessage("裁决内容为空", "请填写判断依据或下一步安排。", "返回"); return; }
        _store.SetVerdict(roomId, verdict); _store.AddMessage(roomId, null, "主持人裁决", verdict); LoadDiscussions(roomId); StatusText.Text = "主持人裁决已保存。";
    }

    private async void Intervene_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) { SendMessage(); return; }
        var input = new TextBox { PlaceholderText = "补充背景、纠正方向或增加约束", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100 };
        var dialog = new ContentDialog { Title = "主持人介入", Content = input, PrimaryButtonText = "发送介入", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        _store.AddMessage(_roomId.Value, null, "主持人介入", input.Text.Trim()); LoadDiscussions(_roomId); StatusText.Text = "介入内容已加入讨论。";
        if (_running) { _running = false; StatusText.Text = "已记录介入，当前 AI 回复完成后暂停。"; }
    }

    private async void Summarize_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null || _busy) return;
        var agent = ConfiguredAgents().FirstOrDefault();
        if (agent is null) { await ShowMessage("尚无已配置角色", "请先配置至少一个 AI 角色。", "确定"); return; }
        await UpdateSummaryAsync(agent, _roomId.Value); StatusText.Text = "阶段总结已更新。";
    }

    private async void ImportFile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        foreach (var extension in SupportedDocumentExtensions) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        if (file is not null) await ImportDocumentAsync(file);
    }

    private static readonly string[] SupportedDocumentExtensions = [
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".html", ".htm", ".log",
        ".yaml", ".yml", ".toml", ".ini", ".conf", ".properties", ".tex", ".bib", ".rst", ".adoc",
        ".py", ".ipynb", ".r", ".sql", ".c", ".h", ".cpp", ".cs", ".java", ".js", ".ts", ".jsx", ".tsx",
        ".css", ".scss", ".sh", ".ps1", ".bat", ".docx",
        ".pdf", ".doc", ".ppt", ".pptx", ".xls", ".xlsx", ".rtf", ".odt", ".ods", ".odp", ".epub", ".ofd",
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".jp2"
    ];
    private static readonly HashSet<string> MinerUExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".ppt", ".pptx", ".xls", ".xlsx", ".rtf", ".odt", ".ods", ".odp", ".epub", ".ofd",
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".jp2"
    };

    private void MessageBox_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    private async void MessageBox_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var files = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().ToList();
        e.Handled = true;
        foreach (var file in files) await ImportDocumentAsync(file);
    }

    private async Task ImportDocumentAsync(StorageFile file)
    {
        var extension = Path.GetExtension(file.Name).ToLowerInvariant();
        if (!SupportedDocumentExtensions.Contains(extension))
        {
            await ShowMessage("文件格式暂不支持", "可导入常见文本、代码、Office 文档、PDF 和图片；PDF 与图片通过本机 MinerU 解析或 OCR。", "关闭");
            return;
        }
        try
        {
            var properties = await file.GetBasicPropertiesAsync();
            if (properties.Size > 80 * 1024 * 1024) throw new InvalidOperationException("文件超过 80 MB。请先缩小 PDF 页范围或拆分文件。" );
            var content = await Task.Run(() => ExtractDocument(file.Path, extension, _minerUTier));
            if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("没有从该文件中提取到可分析文本。");
            if (content.Length > 2_000_000) throw new InvalidOperationException("提取文本超过 200 万字符。请先缩小文件范围再导入。" );

            var focus = new TextBox { Text = "提炼主要观点、论证结构、方法信息和可用于当前研究的问题。", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
            var segmentCount = (content.Length + 5999) / 6000;
            var dialog = new ContentDialog
            {
                Title = $"导入 {file.Name}",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = $"{content.Length:N0} 个字符 · 自动分为 {segmentCount} 段" },
                        new TextBlock { Text = "分析时会逐段发送给 AI，每段约 6000 字符，完成后继续下一段。", TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("NavigationSecondaryBrush") },
                        new TextBlock { Text = "分析重点" },
                        focus
                    }
                },
                PrimaryButtonText = "仅保存并分段",
                SecondaryButtonText = "保存并分析首段",
                CloseButtonText = "取消",
                XamlRoot = Content.XamlRoot
            };
            var importResult = await dialog.ShowAsync();
            if (importResult == ContentDialogResult.None) return;

            long roomId;
            if (_roomId is long existingRoom) roomId = existingRoom;
            else
            {
                var title = Path.GetFileNameWithoutExtension(file.Name);
                roomId = _store.CreateDiscussion(title, $"基于附件《{file.Name}》进行学术分析。重点：{focus.Text.Trim()}", _workspaceId, null);
            }
            _store.AddAttachment(roomId, file.Name, content, focus.Text.Trim()[..Math.Min(1000, focus.Text.Trim().Length)]);
            _store.AddMessage(roomId, null, "你", $"已导入文件《{file.Name}》，共 {segmentCount} 段。分析重点：{focus.Text.Trim()}");
            LoadDiscussions(roomId);
            StatusText.Text = $"文件已安全保存并分为 {segmentCount} 段；每次分析一段。";
            if (importResult == ContentDialogResult.Secondary)
            {
                await Task.Yield();
                await ContinueFileAnalysisAsync();
            }
        }
        catch (Exception error)
        {
            await ShowMessage("无法导入文件", error.Message, "关闭");
        }
    }

    private static string ExtractDocument(string path, string extension, string minerUTier = "standard")
    {
        if (MinerUExtensions.Contains(extension)) return ExtractWithMinerU(path, extension, minerUTier);
        if (extension == ".docx")
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.GetEntry("word/document.xml") ?? throw new InvalidOperationException("DOCX 中找不到正文文档。" );
            using var stream = entry.Open();
            var document = XDocument.Load(stream);
            XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            return string.Join(Environment.NewLine, document.Descendants(word + "p")
                .Select(paragraph => string.Concat(paragraph.Descendants(word + "t").Select(text => text.Value)))
                .Where(paragraph => !string.IsNullOrWhiteSpace(paragraph)));
        }

        string text;
        try
        {
            using var reader = new StreamReader(path, new UTF8Encoding(false, true), true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = File.ReadAllText(path, Encoding.GetEncoding(936));
        }
        if (extension is ".html" or ".htm")
        {
            text = Regex.Replace(text, "<(script|style)\\b[^>]*>[\\s\\S]*?</\\1>", " ", RegexOptions.IgnoreCase);
            return WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", " "));
        }
        return text;
    }

    private static string ExtractWithMinerU(string path, string extension, string tier)
    {
        var usesQualityTier = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
            extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".jp2";
        var effectiveTier = usesQualityTier && tier == "flash" ? "flash" : usesQualityTier ? "standard" : "flash";
        var arguments = new List<string>
        {
            "parse", path, "--json", "--tier", effectiveTier,
            "--limit", "2000000", "--wait", "600"
        };
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add("--pages");
            arguments.Add("all");
        }
        var result = RunMinerU(arguments, TimeSpan.FromMinutes(11));
        if (result.StandardOutput.Contains("server_not_running", StringComparison.Ordinal))
        {
            AppLog.Info("Starting MinerU local service");
            RunMinerU(["server", "start"], TimeSpan.FromSeconds(45));
            WaitForMinerUService(TimeSpan.FromSeconds(60), tier);
            result = RunMinerU(arguments, TimeSpan.FromMinutes(11));
        }
        try
        {
            using var json = JsonDocument.Parse(result.StandardOutput);
            if (json.RootElement.TryGetProperty("error", out var error))
            {
                var code = error.TryGetProperty("code", out var codeValue) ? codeValue.GetString() ?? "" : "";
                var message = error.TryGetProperty("message", out var messageValue) ? messageValue.GetString() ?? "" : "";
                throw new InvalidOperationException(code == "quality_tier_unavailable"
                    ? "MinerU 当前没有可用的标准解析引擎。请在设置中改用“快速预览（flash）”，或完成 MinerU 本地模型与服务配置。"
                    : $"MinerU 解析失败（{code}）：{message}");
            }
            if (!json.RootElement.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Object ||
                !content.TryGetProperty("content", out var textValue) ||
                textValue.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("MinerU 尚未返回可读取文本，请稍后重试。");
            }
            var text = textValue.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("MinerU 没有识别到可读取文字。");
            return text;
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException($"MinerU 返回了无法识别的结果。\n{result.Error}\n{error.Message}");
        }
    }

    private static (int ExitCode, string StandardOutput, string Error) RunMinerU(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        try
        {
            var start = new ProcessStartInfo("mineru")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 MinerU。");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)Math.Min(int.MaxValue, timeout.TotalMilliseconds)))
            {
                try { process.Kill(true); } catch { }
                throw new InvalidOperationException("MinerU 解析超时。请缩小文件或使用快速预览档位。");
            }
            Task.WaitAll(output, error);
            return (process.ExitCode, output.Result, error.Result);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("未找到 mineru.exe。请先安装 MinerU 4.x，或将其加入 PATH。", error);
        }
    }

    private static void WaitForMinerUService(TimeSpan timeout, string tier)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var status = RunMinerU(["server", "status", "--json"], TimeSpan.FromSeconds(15));
            try
            {
                using var json = JsonDocument.Parse(status.StandardOutput);
                var root = json.RootElement;
                if (root.TryGetProperty("running", out var running) && running.GetBoolean() &&
                    root.TryGetProperty("parse_server", out var parseServer) &&
                    parseServer.TryGetProperty("local", out var local) &&
                    local.TryGetProperty("healthy", out var healthy) && healthy.GetBoolean())
                    return;
            }
            catch (JsonException)
            {
            }
            Thread.Sleep(1500);
        }
        AppLog.Warning($"MinerU service did not become healthy within timeout; tier={tier}");
    }

    private static WorkspaceContextResult ReadWorkspaceContext(string root, string minerUTier)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return new("资料文件夹不存在或尚未设置。", []);
        var files = new List<FileInfo>();
        var pending = new Stack<string>();
        var skippedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", ".hg", ".vs", ".idea", "node_modules", "bin", "obj", "packages", "dist", "target", ".venv", "venv", "__pycache__"
        };
        pending.Push(root);
        var visitedDirectories = 0;
        while (pending.Count > 0 && visitedDirectories < 240 && files.Count < 160)
        {
            var directory = pending.Pop();
            visitedDirectories++;
            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    var info = new DirectoryInfo(child);
                    if (skippedNames.Contains(info.Name) || info.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint)) continue;
                    pending.Push(child);
                }
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    var extension = Path.GetExtension(path).ToLowerInvariant();
                    if (!SupportedDocumentExtensions.Contains(extension)) continue;
                    var info = new FileInfo(path);
                    var sizeLimit = MinerUExtensions.Contains(extension) ? 25L * 1024 * 1024 : 2L * 1024 * 1024;
                    if (info.Length > sizeLimit) continue;
                    files.Add(info);
                }
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
        }
        if (files.Count == 0) return new("资料文件夹中没有找到受支持的文件。", []);

        var builder = new StringBuilder("以下是资料目录中的受控摘录。只依据这些内容陈述材料证据；摘录之外的内容不得当成已读取。\n");
        var remaining = 8000;
        var included = 0;
        var includedFiles = new List<string>();
        foreach (var file in files.OrderByDescending(item => item.LastWriteTimeUtc).Take(6))
        {
            if (remaining <= 0) break;
            try
            {
                var extension = file.Extension.ToLowerInvariant();
                var text = ExtractDocument(file.FullName, extension, minerUTier).Trim();
                if (text.Length == 0) continue;
                var excerpt = text[..Math.Min(text.Length, Math.Min(2000, remaining))];
                var relativePath = Path.GetRelativePath(root, file.FullName);
                builder.Append("\n## ").Append(relativePath).Append('\n').Append(excerpt).Append('\n');
                remaining -= excerpt.Length;
                included++;
                includedFiles.Add(relativePath);
            }
            catch (Exception error)
            {
                AppLog.Warning($"Workspace file skipped: {file.FullName}; {error.Message}");
            }
        }
        if (included == 0) return new("资料文件夹中的文件暂时无法读取。", []);
        return new(builder.ToString(), includedFiles);
    }

    private async void ResumeFile_Click(object sender, RoutedEventArgs e) => await ContinueFileAnalysisAsync();

    private async Task ContinueFileAnalysisAsync()
    {
        if (_roomId is not long roomId || _busy || _running) return;
        var attachment = _store.PendingAttachment(roomId);
        if (attachment is null) { await ShowMessage("没有待分析文件", "先导入文件，或当前文件已经分析完成。", "确定"); return; }
        if (attachment.CompletedChunks >= attachment.ChunkCount) { _store.SaveAttachmentProgress(attachment.Id, attachment.Summary, attachment.ChunkCount, "complete"); UpdateView(); return; }
        var agent = AgentBox.SelectedItem is ComboBoxItem { Tag: long agentId }
            ? _store.DiscussionAgents(roomId).Select(item => item.Agent).FirstOrDefault(item => item.Id == agentId)
            : null;
        if (agent is null || string.IsNullOrWhiteSpace(agent.Model) || string.IsNullOrWhiteSpace(agent.Endpoint))
        {
            await ShowMessage("角色尚未配置", "请选择并配置一个可用的 AI 角色后再分析文件。", "关闭");
            return;
        }

        var chunkIndex = attachment.CompletedChunks;
        var start = chunkIndex * 6000;
        var length = Math.Min(6000, attachment.Content.Length - start);
        var chunk = attachment.Content.Substring(start, length);
        var total = attachment.ChunkCount;
        var request = $"分析附件《{attachment.Name}》第 {chunkIndex + 1}/{total} 段。分析重点：{attachment.Focus}\n\n请只依据本段内容，提取与重点相关的信息、原文依据及不确定之处。不要推断未出现的结果，不要编造引用。若是论文材料，区分作者陈述、你的解释与待核查信息。\n\n此前分段摘要：\n{attachment.Summary[^Math.Min(2500, attachment.Summary.Length)..]}\n\n本段原文：\n{chunk}";
        _busy = true;
        SetAgentActivity(agent.Id);
        StatusText.Text = $"正在分析 {attachment.Name} · 第 {chunkIndex + 1}/{total} 段";
        UpdateView();
        try
        {
            var reply = await AiClient.CompleteAsync(agent, [("system", $"你是{agent.Name}，职责：{agent.Role}。请基于用户给出的文本做可追溯的学术分析，不虚构资料。"), ("user", request)], LimitTokens(2600));
            _store.AddUsage(roomId, agent.Id, "文件分段", reply.InputTokens, reply.OutputTokens);
            var next = chunkIndex + 1;
            var status = next >= total ? "complete" : "pending";
            var combined = $"{attachment.Summary}\n\n### 第 {next} 段分析\n\n{reply.Text}";
            if (combined.Length > 20000) combined = combined[^20000..];
            _store.SaveAttachmentProgress(attachment.Id, combined, next, status);
            var source = $"{attachment.Name}（第 {next}/{total} 段）";
            _store.AddMessage(roomId, agent.Id, $"{agent.Name} · 文件分析 {next}/{total}", reply.Text, source);
            if (_roomId == roomId) { AddMessageCard(_store.RecentMessages(roomId, 1)[^1]); ScrollToEnd(); }
            if (_roomId == roomId) RoundSourcesText.Text = source;
            StatusText.Text = status == "complete" ? "文件分段分析已完成。" : $"已完成 {next}/{total} 段；可以继续，也可先讨论当前发现。";
        }
        catch (Exception error)
        {
            StatusText.Text = "本段分析失败，进度未推进。";
            await ShowMessage("文件分析失败", error.Message, "关闭");
        }
        finally { _busy = false; SetAgentActivity(null); UpdateView(); }
    }

    private async void BackupMenu_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog { Title = "数据备份", Content = "备份包含讨论数据库、导出文件和本机加密保存的模型密钥。密钥只能由当前 Windows 用户账户解密。", PrimaryButtonText = "创建备份", SecondaryButtonText = "从备份恢复", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary) await CreateBackupAsync();
        else if (result == ContentDialogResult.Secondary) await RestoreBackupAsync();
    }

    private async Task CreateBackupAsync()
    {
        if (_busy || _running) { await ShowMessage("暂时无法备份", "请先暂停讨论并等待当前 AI 请求结束。", "关闭"); return; }
        Directory.CreateDirectory(_store.BackupsDirectory);
        var target = Path.Combine(_store.BackupsDirectory, $"论室备份-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var dataRoot = Path.GetFullPath(_store.DataDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(target).StartsWith(dataRoot, StringComparison.OrdinalIgnoreCase)) { await ShowMessage("备份位置无效", "请在设置中把备份文件夹改到数据总目录以外。", "关闭"); return; }
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            _store.Checkpoint();
            DataStore.CreateBackupArchive(_store.DataDirectory, _store.DiscussionsDirectory, _store.TrashDirectory, temporary);
            File.Move(temporary, target, true);
            StatusText.Text = $"备份已保存：{target}";
        }
        catch (Exception error) { if (File.Exists(temporary)) File.Delete(temporary); await ShowMessage("备份失败", error.Message, "关闭"); }
    }

    private async Task RestoreBackupAsync()
    {
        if (_busy || _running) { await ShowMessage("暂时无法恢复", "请先暂停讨论并等待当前 AI 请求结束。", "关闭"); return; }
        var picker = new FileOpenPicker(); InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".zip");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        var confirm = new ContentDialog { Title = "恢复备份", Content = "论室会切换到备份中的数据。当前数据目录会保留，不会被覆盖。", PrimaryButtonText = "恢复并切换", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        var previous = _store.DataDirectory;
        var previousStorage = StoragePathSettings.Load(previous);
        try
        {
            var restored = DataStore.ExtractBackup(file.Path);
            _store.Dispose();
            DataStore.ConfigureDirectory(restored);
            StoragePathSettings.Save(previousStorage with
            {
                Discussions = Path.Combine(restored, "讨论"),
                Trash = Path.Combine(restored, "回收站")
            });
            _store = new DataStore(restored); AiClient.DataDirectory = restored; _roomId = null;
            LoadAgents(); LoadDiscussions(); UpdateView();
            await ShowMessage("恢复完成", $"已切换到恢复副本：\n{restored}\n原数据仍保留在：\n{previous}", "确定");
        }
        catch (Exception error)
        {
            try { DataStore.ConfigureDirectory(previous); } catch { }
            StoragePathSettings.Save(previousStorage);
            _store = new DataStore(previous); AiClient.DataDirectory = previous; _roomId = null;
            LoadAgents(); LoadDiscussions(); UpdateView();
            await ShowMessage("恢复失败", error.Message, "关闭");
        }
    }

    private async void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        var cutoff = DateTime.Now.AddDays(-14);
        List<CleanupFile> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(_store.DataDirectory, "*", SearchOption.AllDirectories)
                .Where(path => !path.Contains(Path.DirectorySeparatorChar + "keys" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !path.Contains(Path.DirectorySeparatorChar + "讨论" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .Select(path => new FileInfo(path))
                .Where(file => file.LastWriteTime < cutoff && (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase)))
                .Select(file => new CleanupFile(file.FullName, file.Length, file.LastWriteTime)).Take(500).ToList();
        }
        catch (Exception error) { await ShowMessage("扫描失败", error.Message, "关闭"); return; }
        if (candidates.Count == 0) { await ShowMessage("清理预览", "没有发现超过 14 天且可安全清理的临时文件或日志。聊天记录、数据库、密钥和讨论文件不在清理范围内。", "关闭"); return; }
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 420, MinWidth = 480 };
        foreach (var item in candidates) list.Items.Add(new ListViewItem { Tag = item, Content = $"{Path.GetFileName(item.Path)} · {item.Size / 1024d:N1} KB · {item.LastWriteTime:g}\n{item.Path}" });
        var selectAll = new Button { Content = "全选" };
        selectAll.Click += (_, _) =>
        {
            if (list.SelectedItems.Count == list.Items.Count) { list.SelectedItems.Clear(); selectAll.Content = "全选"; }
            else { list.SelectAll(); selectAll.Content = "取消全选"; }
        };
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(new TextBlock { Text = $"找到 {candidates.Count} 个仅含临时文件或旧日志的候选项。" }); form.Children.Add(selectAll); form.Children.Add(list);
        var dialog = new ContentDialog { Title = "清理预览", Content = form, PrimaryButtonText = "删除所选", CloseButtonText = "保留", XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var selected = list.SelectedItems.OfType<ListViewItem>().Select(row => row.Tag).OfType<CleanupFile>().ToList();
        if (selected.Count == 0) return;
        if (!await ConfirmPermanentDeleteAsync($"将删除所选 {selected.Count} 个旧临时文件或日志，无法通过回收站恢复。")) return;
        var root = Path.GetFullPath(_store.DataDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var deleted = 0;
        foreach (var item in selected)
        {
            var full = Path.GetFullPath(item.Path);
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) { File.Delete(full); deleted++; }
        }
        await ShowMessage("清理完成", $"已删除 {deleted} 个文件。", "关闭");
    }

    private async void DataFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(); picker.FileTypeFilter.Add("*"); InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        var previous = _store.DataDirectory;
        var previousStorage = StoragePathSettings.Load(previous);
        var target = Path.GetFullPath(folder.Path);
        if (string.Equals(Path.GetFullPath(previous), target, StringComparison.OrdinalIgnoreCase)) return;
        if (_busy || _running) { await ShowMessage("暂时无法迁移", "请先暂停讨论并等待当前 AI 请求结束。", "关闭"); return; }
        try
        {
            if (File.Exists(Path.Combine(target, "room.sqlite3")))
            {
                var confirm = new ContentDialog
                {
                    Title = "切换到已有数据目录",
                    Content = $"该目录包含论室数据库。\n\n切换到：\n{target}\n\n切换只改变当前使用的数据目录，不会覆盖或删除任何数据库。",
                    PrimaryButtonText = "切换",
                    CloseButtonText = "取消",
                    XamlRoot = Content.XamlRoot
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                _store.Dispose();
                DataStore.ConfigureDirectory(target);
                _store = new DataStore(target);
                AiClient.DataDirectory = target;
                _roomId = null;
                LoadAgents(); LoadDiscussions(); UpdateView();
                await ShowMessage("数据目录已切换", $"当前使用：\n{target}", "确定");
                return;
            }
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new InvalidOperationException("目标目录非空，但不包含论室数据库，也不是安全的迁移目标。");
            _store.Dispose();
            var migrated = DataStore.MigrateDirectory(previous, target);
            string Relocate(string path)
            {
                var root = Path.GetFullPath(previous).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(path);
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(migrated, Path.GetRelativePath(previous, full))
                    : path;
            }
            StoragePathSettings.Save(previousStorage with
            {
                Discussions = Relocate(previousStorage.Discussions),
                Trash = Relocate(previousStorage.Trash)
            });
            _store = new DataStore(migrated);
            AiClient.DataDirectory = migrated;
            LoadAgents(); LoadDiscussions(); UpdateView();
            await ShowMessage("迁移完成", $"本机讨论数据已移至：\n{migrated}", "确定");
        }
        catch (Exception error)
        {
            try { DataStore.ConfigureDirectory(previous); } catch { }
            StoragePathSettings.Save(previousStorage);
            _store = new DataStore(previous);
            AiClient.DataDirectory = previous;
            LoadAgents(); LoadDiscussions(); UpdateView();
            await ShowMessage("迁移失败", error.Message, "关闭");
        }
    }

    private async Task<string?> PickFolderAsync(string description)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private void ReloadStorage()
    {
        _store = new DataStore(_store.DataDirectory);
        AiClient.DataDirectory = _store.DataDirectory;
        _roomId = null;
        LoadAgents();
        LoadDiscussions();
        UpdateView();
    }

    private async Task ChangeDiscussionsFolderAsync()
    {
        if (_busy || _running) { await ShowMessage("暂时无法迁移", "请先暂停讨论并等待当前 AI 请求结束。", "关闭"); return; }
        var selected = await PickFolderAsync("选择新的讨论文件夹");
        if (string.IsNullOrWhiteSpace(selected)) return;
        var source = _store.DiscussionsDirectory;
        var target = Path.GetFullPath(selected);
        if (string.Equals(Path.GetFullPath(source), target, StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(Path.GetFullPath(_store.DataDirectory), target, StringComparison.OrdinalIgnoreCase) ||
            PathsOverlap(target, _store.TrashDirectory) ||
            PathsOverlap(target, _store.BackupsDirectory))
        {
            await ShowMessage("文件夹位置冲突", "讨论目录不能直接使用数据总目录，也不能与回收站或备份目录互相包含。", "关闭");
            return;
        }
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            await ShowMessage("文件夹不是空的", "请选择一个空文件夹作为新的讨论文件夹。", "关闭");
            return;
        }
        var dataDirectory = _store.DataDirectory;
        var previous = StoragePathSettings.Load(dataDirectory);
        try
        {
            _store.Dispose();
            DataStore.MoveManagedDirectory(source, target);
            StoragePathSettings.Save(previous with { Discussions = target });
            _store = new DataStore(dataDirectory);
            AiClient.DataDirectory = dataDirectory;
            _roomId = null;
            LoadAgents(); LoadDiscussions(); UpdateView();
            await ShowMessage("讨论文件夹已更新", target, "确定");
        }
        catch (Exception error)
        {
            StoragePathSettings.Save(previous);
            if (Directory.Exists(target) && !Directory.Exists(source)) DataStore.MoveManagedDirectory(target, source);
            _store = new DataStore(dataDirectory);
            AiClient.DataDirectory = dataDirectory;
            await ShowMessage("更改失败", error.Message, "关闭");
        }
    }

    private async Task ChangeTrashFolderAsync()
    {
        if (_store.TrashItems().Count > 0) { await ShowMessage("请先清空回收站", "为避免丢失回收站内容，清空或恢复后再更改回收站文件夹。", "关闭"); return; }
        var selected = await PickFolderAsync("选择新的回收站文件夹");
        if (string.IsNullOrWhiteSpace(selected)) return;
        var target = Path.GetFullPath(selected);
        if (string.Equals(Path.GetFullPath(_store.TrashDirectory), target, StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(Path.GetFullPath(_store.DataDirectory), target, StringComparison.OrdinalIgnoreCase) ||
            PathsOverlap(target, _store.DiscussionsDirectory) ||
            PathsOverlap(target, _store.BackupsDirectory))
        {
            await ShowMessage("文件夹位置冲突", "回收站目录不能直接使用数据总目录，也不能与讨论目录或备份目录互相包含。", "关闭");
            return;
        }
        var dataDirectory = _store.DataDirectory;
        var previous = StoragePathSettings.Load(dataDirectory);
        try
        {
            Directory.CreateDirectory(target);
            StoragePathSettings.Save(previous with { Trash = target });
            ReloadStorage();
            await ShowMessage("回收站文件夹已更新", _store.TrashDirectory, "确定");
        }
        catch (Exception error)
        {
            StoragePathSettings.Save(previous);
            ReloadStorage();
            await ShowMessage("更改失败", error.Message, "关闭");
        }
    }

    private async Task ChangeBackupsFolderAsync()
    {
        var selected = await PickFolderAsync("选择新的备份文件夹");
        if (string.IsNullOrWhiteSpace(selected)) return;
        var target = Path.GetFullPath(selected);
        if (string.Equals(Path.GetFullPath(_store.BackupsDirectory), target, StringComparison.OrdinalIgnoreCase)) return;
        var dataRoot = Path.GetFullPath(_store.DataDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if ((target + Path.DirectorySeparatorChar).StartsWith(dataRoot, StringComparison.OrdinalIgnoreCase) ||
            PathsOverlap(target, _store.DiscussionsDirectory) ||
            PathsOverlap(target, _store.TrashDirectory))
        {
            await ShowMessage("备份位置无效", "备份文件夹不能位于数据总目录、讨论目录或回收站目录内部。", "关闭");
            return;
        }
        var dataDirectory = _store.DataDirectory;
        var previous = StoragePathSettings.Load(dataDirectory);
        try
        {
            Directory.CreateDirectory(target);
            StoragePathSettings.Save(previous with { Backups = target });
            ReloadStorage();
            await ShowMessage("备份文件夹已更新", _store.BackupsDirectory, "确定");
        }
        catch (Exception error)
        {
            StoragePathSettings.Save(previous);
            ReloadStorage();
            await ShowMessage("更改失败", error.Message, "关闭");
        }
    }

    private static bool PathsOverlap(string first, string second)
    {
        var left = Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar);
        var right = Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
            left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task OpenStorageFolderAsync(string path)
    {
        Directory.CreateDirectory(path);
        await Windows.System.Launcher.LaunchFolderPathAsync(path);
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is null) return;
        var path = _store.RoomDirectory(_roomId.Value); Directory.CreateDirectory(path);
        await Windows.System.Launcher.LaunchFolderPathAsync(path);
    }

    private async void OpenMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId) return;
        var path = _store.MemoryDirectory(roomId);
        await Windows.System.Launcher.LaunchFolderPathAsync(path);
    }

    private void UpdateWorkspaceSourceIndicator()
    {
        var path = _roomId is long roomId
            ? _store.ResearchDirectoryForRoom(roomId)
            : _store.GetWorkspace(_workspaceId)?.LocalPath ?? "";
        WorkspaceSourceText.Text = !_readWorkspaceFiles
            ? "工作区资料：读取已关闭；可在“设置 → 讨论与 AI”中开启。"
            : string.IsNullOrWhiteSpace(path)
            ? "工作区资料：尚未设置；可在左侧目录右键设置。"
            : $"工作区资料：{path}\n每次调用最多读取 6 个文件、约 8000 字符的受控摘录。";
        ToolTipService.SetToolTip(WorkspaceSourceText, string.IsNullOrWhiteSpace(path) ? "尚未设置本地资料文件夹" : path);
    }

    private async void OpenWorkspaceSource_Click(object sender, RoutedEventArgs e)
    {
        var path = _roomId is long roomId
            ? _store.ResearchDirectoryForRoom(roomId)
            : _store.GetWorkspace(_workspaceId)?.LocalPath ?? "";
        if (string.IsNullOrWhiteSpace(path)) { await ShowMessage("尚未设置资料文件夹", "在左侧目录右键工作区或文件夹，选择“设置资料文件夹”。", "关闭"); return; }
        await OpenStorageFolderAsync(path);
    }

    private void LoadOlder_Click(object sender, RoutedEventArgs e)
    {
        if (_roomId is not long roomId || _oldestMessageId == 0) return;
        var older = _store.MessagesBefore(roomId, _oldestMessageId, 100);
        if (older.Count == 0) { LoadOlderButton.Visibility = Visibility.Collapsed; return; }
        var recentCards = ChatPanel.Children.ToList();
        ChatPanel.Children.Clear();
        _renderedMessageCount = 0;
        foreach (var message in older) AddMessageCard(message);
        foreach (var card in recentCards) ChatPanel.Children.Add(card);
        _renderedMessageCount += recentCards.Count;
        _oldestMessageId = older[0].Id;
        LoadOlderButton.Visibility = _store.MessageCount(roomId) > _renderedMessageCount ? Visibility.Visible : Visibility.Collapsed;
    }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DiscussionTree is null) return;
        var query = SearchBox.Text.Trim();
        _pendingSearchQuery = query;
        var searching = query.Length > 0;
        DiscussionTree.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        SearchResults.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        _searchTimer?.Stop();
        if (!searching)
        {
            SearchResults.ItemsSource = null;
            LoadDiscussions();
            return;
        }
        if (_searchTimer is null)
        {
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(160);
            _searchTimer.IsRepeating = false;
            _searchTimer.Tick += (_, _) => RunSearch(_pendingSearchQuery);
        }
        _searchTimer.Start();
    }

    private void RunSearch(string query)
    {
        if (query.Length == 0 || query != _pendingSearchQuery) return;
        var rows = new List<ListViewItem>();
        foreach (var hit in _store.Search(query))
        {
            var detail = hit.Kind switch
            {
                "发言" => $"发言 · {Excerpt(hit.Detail, query)}",
                "文件" => $"文件 · {hit.Detail}",
                _ => hit.Detail
            };
            rows.Add(new ListViewItem { Tag = hit, Content = new StackPanel { Spacing = 3, Children = { new TextBlock { Text = hit.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, new TextBlock { Text = detail, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("NavigationSecondaryBrush") } } } });
        }
        SearchResults.ItemsSource = rows;
    }

    private void SearchResult_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListViewItem { Tag: SearchHit hit }) return;
        _pendingMessageId = hit.MessageId;
        LoadDiscussions(hit.RoomId);
    }

    private static string Excerpt(string text, string query)
    {
        var index = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
        if (index < 0) return text[..Math.Min(150, text.Length)];
        var start = Math.Max(0, index - 55);
        var length = Math.Min(180, text.Length - start);
        return (start > 0 ? "…" : "") + text.Substring(start, length) + (start + length < text.Length ? "…" : "");
    }

    private void RenderMessages()
    {
        if (_roomId is not long id) return;
        ChatPanel.Children.Clear(); _renderedMessageCount = 0;
        var recent = _store.RecentMessages(id, 100);
        foreach (var message in recent) AddMessageCard(message);
        _oldestMessageId = recent.FirstOrDefault()?.Id ?? 0;
        LoadOlderButton.Visibility = _store.MessageCount(id) > recent.Count ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void MessageBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0)
        { e.Handled = true; SendMessage(); }
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var control = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (control && e.Key == Windows.System.VirtualKey.N)
        {
            e.Handled = true; NewDiscussion_Click(this, new RoutedEventArgs());
        }
        else if (e.Key == Windows.System.VirtualKey.F2 && DiscussionTree.SelectedNode?.Content is NavigationNode selectedNode)
        {
            e.Handled = true;
            var item = new MenuFlyoutItem { Tag = selectedNode.Kind == "room" ? selectedNode.Id : selectedNode };
            if (selectedNode.Kind == "room") RenameDiscussion_Click(item, new RoutedEventArgs());
            else if (selectedNode.Kind == "workspace") RenameWorkspace_Click(item, new RoutedEventArgs());
            else if (selectedNode.Kind == "folder" && selectedNode.Id > 0) RenameFolder_Click(item, new RoutedEventArgs());
        }
        else if (e.Key == Windows.System.VirtualKey.Escape && (_busy || _running))
        {
            e.Handled = true; Pause_Click(this, new RoutedEventArgs());
        }
        else if (control && shift && e.Key == Windows.System.VirtualKey.E)
        {
            e.Handled = true; Export_Click(this, new RoutedEventArgs());
        }
    }

    private List<Agent> ConfiguredAgents() => _roomAgentLookup.Values
        .Where(agent => _selectedAgentIds.Contains(agent.Id))
        .Where(agent => !string.IsNullOrWhiteSpace(agent.Model) && !string.IsNullOrWhiteSpace(agent.Endpoint))
        .ToList();
    private int LimitTokens(int requested) => Math.Clamp(Math.Min(requested, _maxOutputTokens), 256, 16000);
    private void ScrollToEnd() => ChatScroll.ChangeView(null, ChatScroll.ExtentHeight, null);
    private static SolidColorBrush BrushFromHex(string hex)
    {
        try { var value = hex.TrimStart('#'); return new SolidColorBrush(Color.FromArgb(255, Convert.ToByte(value[..2], 16), Convert.ToByte(value[2..4], 16), Convert.ToByte(value[4..6], 16))); }
        catch { return new SolidColorBrush(Color.FromArgb(255, 40, 122, 120)); }
    }
    private Brush ThemeBrush(string key)
    {
        var theme = RootGrid.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        var dictionary = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme];
        return (Brush)dictionary[key];
    }
    private static void AnimateIn(UIElement element, double delaySeconds = 0)
    {
        try
        {
            if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.Opacity = 0;
            visual.Offset = new Vector3(0, 8, 0);
            var easing = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.8f), new Vector2(0.2f, 1f));
            var duration = TimeSpan.FromMilliseconds(190);
            var delay = TimeSpan.FromSeconds(Math.Max(0, delaySeconds));
            var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 1f, easing);
            opacity.Duration = duration;
            opacity.DelayTime = delay;
            var offset = visual.Compositor.CreateVector3KeyFrameAnimation();
            offset.InsertKeyFrame(1f, Vector3.Zero, easing);
            offset.Duration = duration;
            offset.DelayTime = delay;
            visual.StartAnimation("Opacity", opacity);
            visual.StartAnimation("Offset", offset);
        }
        catch
        {
        }
    }
    private static string SafeFileName(string name) => Regex.Replace(name, "[<>:\"/\\\\|?*\\x00-\\x1f]", "_").Trim(' ', '.');
    private async Task ShowMessage(string title, string content, string close) { var dialog = new ContentDialog { Title = title, Content = content, CloseButtonText = close, XamlRoot = Content.XamlRoot }; await dialog.ShowAsync(); }
}
