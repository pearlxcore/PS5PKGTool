using System.Diagnostics;
using System.Text.Json;
using DarkUI.Controls;
using DarkUI.Forms;
using PS5PKGTool.Core.Backends;
using PS5PKGTool.Core.Builders;
using PS5PKGTool.Core.Services;
using PS5PKGTool.Core.Tasks;
using PS5PKGTool.Ffpfsc;
using PS5PKGTool.Infrastructure;
using UFS2Tool;

namespace PS5PKGTool.Forms;

public partial class MainForm
{
    private readonly PackageTaskQueue _taskQueue = new();
    private readonly System.Windows.Forms.Timer _taskRefreshTimer = new() { Interval = 250 };
    // LibProsperoPkg reports whole percents only, so a large build can go several seconds between
    // reports while still advancing; keep this well above that gap.
    private static readonly TimeSpan TaskIdleThreshold = TimeSpan.FromSeconds(10);
    private bool _taskRefreshPending;
    private readonly HashSet<string> _notifiedTasks = new(StringComparer.Ordinal);
    private bool _autoFollowRunning = true;
    private bool _suppressFollowSync;
    private bool _suppressTaskSelection;
    private bool _taskGroupByStatus;
    private readonly Dictionary<string, DataGridViewRow> _taskRows = new(StringComparer.Ordinal);
    private string _taskGridSignature = string.Empty;
    private string? _lastFollowedTaskId;
    private string? _pendingSelectTaskId;
    private int _taskIdleRefreshTicks;

    private void InitializeTaskQueue()
    {
        _taskQueue.TasksChanged += TaskQueue_Changed;
        _taskRefreshTimer.Tick += (_, _) =>
        {
            // Progress reports can be minutes apart while one large file is written. Refresh the
            // running task at least once a second so elapsed time and the working state stay live.
            if (_taskQueue.Tasks.Any(task => task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling))
            {
                _taskIdleRefreshTicks++;
                if (_taskIdleRefreshTicks >= 4)
                {
                    _taskIdleRefreshTicks = 0;
                    _taskRefreshPending = true;
                }
            }
            else
            {
                _taskIdleRefreshTicks = 0;
            }
            FlushTaskRefresh();
        };
        _taskRefreshTimer.Start();
        _taskQueue.SetPersistencePath(TaskQueuePath());
        int restored = _taskQueue.RestoreFromDisk(RebuildTask);
        if (restored > 0) _taskRefreshPending = true;
        chkTaskAutoStart.Checked = _taskQueue.AutoStart;
        cboTaskGroup.SelectedIndex = 0;
        RefreshTaskGrid();
    }

    private void chkTaskAutoStart_CheckedChanged(object? sender, EventArgs e) => _taskQueue.AutoStart = chkTaskAutoStart.Checked;

    private void cboTaskGroup_SelectedIndexChanged(object? sender, EventArgs e)
    {
        _taskGroupByStatus = cboTaskGroup.SelectedIndex == 1;
        RefreshTaskGrid();
    }

    private void btnTaskStart_Click(object? sender, EventArgs e) => _taskQueue.StartNext();

    private void btnTaskCancel_Click(object? sender, EventArgs e) => CancelSelectedTask();

    private void btnTaskRetry_Click(object? sender, EventArgs e) => RetrySelectedTask();

    private void btnTaskRemove_Click(object? sender, EventArgs e) => RemoveSelectedTask();

    private void btnTaskOpen_Click(object? sender, EventArgs e) => OpenSelectedTaskOutput();

    private void btnTaskClear_Click(object? sender, EventArgs e)
    {
        _taskQueue.ClearCompleted();
        RefreshTaskGrid();
    }

    private void gridTasks_SelectionChanged(object? sender, EventArgs e)
    {
        // Selecting a task manually turns follow off so the running task stops stealing focus.
        if (!_suppressTaskSelection && _autoFollowRunning)
        {
            _autoFollowRunning = false;
            SyncFollowCheckbox();
        }
        UpdateTaskDetails();
    }

    private void chkTaskFollow_CheckedChanged(object? sender, EventArgs e)
    {
        if (_suppressFollowSync) return;
        _autoFollowRunning = chkTaskFollow.Checked;
        RefreshTaskGrid();
    }

    /// <summary>Mirrors <see cref="_autoFollowRunning"/> into the checkbox without re-entering its handler.</summary>
    private void SyncFollowCheckbox()
    {
        _suppressFollowSync = true;
        try { chkTaskFollow.Checked = _autoFollowRunning; }
        finally { _suppressFollowSync = false; }
    }

    private void gridTasks_CellMouseDown(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.RowIndex >= gridTasks.Rows.Count) return;
        DataGridViewRow row = gridTasks.Rows[e.RowIndex];
        if (gridTasks.IsGroupRow(row)) return;
        gridTasks.ClearSelection();
        row.Selected = true;
        if (e.ColumnIndex >= 0) gridTasks.CurrentCell = row.Cells[e.ColumnIndex];
    }

    private void gridTasks_CellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex >= 0) OpenSelectedTaskOutput();
    }

    private static string TaskQueuePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS5PKGTool", "tasks.json");

    private QueuedPackageTask EnqueueTask(string type, string displayName,
        Func<IProgress<PackageTaskProgress>, CancellationToken, Task> execute,
        string sourcePath = "", string outputPath = "", Action<QueuedPackageTask>? onFinished = null,
        string? payload = null, string operation = "", string sourceFormat = "", string targetFormat = "",
        PackageTaskStage[]? stagePlan = null, string targetQualifier = "")
    {
        var task = new QueuedPackageTask
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = type,
            DisplayName = displayName,
            SourcePath = sourcePath,
            OutputPath = outputPath,
            PersistencePayload = payload,
            Operation = operation,
            SourceFormat = sourceFormat,
            TargetFormat = targetFormat,
            TargetQualifier = targetQualifier,
            StagePlan = stagePlan ?? [],
            Execute = execute
        };
        PackageTaskStatus lastLoggedStatus = PackageTaskStatus.Queued;
        task.Changed += (sender, args) =>
        {
            TaskQueue_Changed(sender, args);
            if (task.Status != lastLoggedStatus)
            {
                LogTaskStatus(task);
                lastLoggedStatus = task.Status;
            }
            if (task.IsTerminal && _notifiedTasks.Add(task.Id))
                RunOnUi(() => onFinished?.Invoke(task));
            if (task.IsTerminal && task.Status == PackageTaskStatus.Completed &&
                _settings.OpenOutputAfterTask && !string.IsNullOrEmpty(task.OutputPath) &&
                _notifiedTasks.Add("open:" + task.Id))
                RunOnUi(() => OpenOutputFolder(task.OutputPath));
        };
        _taskQueue.Enqueue(task);
        Logger.Info($"Queued task: {displayName} (see the Tasks tab)");
        _taskRefreshPending = true;
        // Bring the Tasks workspace forward for every new job and re-enable follow so the running task
        // is selected and scrolled into view.
        if (tabTasks is not null) tabsWorkspace.SelectedTab = tabTasks;
        _autoFollowRunning = true;
        SyncFollowCheckbox();
        _lastFollowedTaskId = null;
        _pendingSelectTaskId = task.Id;
        RefreshTaskGrid();
        return task;
    }

    private void LogTaskStatus(QueuedPackageTask task)
    {
        switch (task.Status)
        {
            case PackageTaskStatus.Running:
                Logger.Info($"Task started: {task.DisplayName}");
                break;
            case PackageTaskStatus.Completed:
                Logger.Info($"Task completed: {task.DisplayName}");
                break;
            case PackageTaskStatus.Failed:
                Logger.Error($"Task failed: {task.DisplayName}: {task.Message}");
                if (task.Failure is not null) Logger.Error(task.Failure.ToString());
                string taskTitle = task.Type == PackageTaskTypes.ImageConvert ? "Conversion" : "Package build";
                if (task.Failure is not null && Ps5DiskSpace.IsInsufficient(task.Failure))
                {
                    string message = Ps5DiskSpace.Describe(task.Failure);
                    RunOnUi(() => AppDialog.ShowError(
                        "Not enough free disk space to complete the task.\n\n" + message +
                        "\n\nFree space, or choose a different working directory or output drive.",
                        taskTitle));
                }
                else if (task.Failure is not null && Ps5DiskSpace.IsDiskFull(task.Failure))
                {
                    string workspace = ScratchPathFor(task) ?? "(unknown)";
                    string output = task.OutputPath.Length > 0 ? "\nOutput: " + task.OutputPath : string.Empty;
                    RunOnUi(() => AppDialog.ShowError(
                        "The drive ran out of space while writing this task.\n\n" +
                        "Working directory: " + workspace + output +
                        "\n\nFree space, or choose a different working directory or output drive.",
                        taskTitle));
                }
                break;
            case PackageTaskStatus.Cancelled:
                Logger.Warn($"Task cancelled: {task.DisplayName}");
                break;
        }
    }

    private void RunOnUi(Action action)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
        else action();
    }

    private void TaskQueue_Changed(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            if (InvokeRequired) BeginInvoke(new Action(() => _taskRefreshPending = true));
            else _taskRefreshPending = true;
        }
        catch (InvalidOperationException) { }
    }

    private void FlushTaskRefresh()
    {
        if (!_taskRefreshPending || IsDisposed) return;
        _taskRefreshPending = false;
        RefreshTaskGrid();
        UpdateOperationState();
    }

    private void RefreshTaskGrid()
    {
        string? selectedId = SelectedTask()?.Id;
        string? followId = _autoFollowRunning
            ? _taskQueue.Tasks.FirstOrDefault(task =>
                task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling)?.Id
            : null;
        IReadOnlyList<QueuedPackageTask> tasks = _taskQueue.Tasks.Where(MatchesTaskFilter).ToArray();

        // Rebuild only when the visible set or its statuses change. Routine progress ticks update the
        // existing rows in place, so the grid no longer jumps to the top or flickers on every tick.
        string signature = (_taskGroupByStatus ? "g|" : "|") +
            string.Join("|", tasks.Select(task => task.Id + ":" + (int)task.Status));
        bool rebuild = !string.Equals(signature, _taskGridSignature, StringComparison.Ordinal);
        bool followChanged = !string.Equals(followId, _lastFollowedTaskId, StringComparison.Ordinal);
        int scrollRow = gridTasks.FirstDisplayedScrollingRowIndex;
        string? pendingSelectId = _pendingSelectTaskId;
        string? targetId = rebuild
            ? (followId is not null && followChanged ? followId : (pendingSelectId ?? selectedId))
            : null;
        bool scrollToTarget = (followId is not null && followChanged) ||
            (targetId is not null && string.Equals(targetId, pendingSelectId, StringComparison.Ordinal));

        gridTasks.SuspendLayout();
        try
        {
            if (rebuild)
            {
                _taskGridSignature = signature;
                _taskRows.Clear();
                if (_taskGroupByStatus)
                {
                    gridTasks.SetGroups(tasks, task => StatusText(task.Status), FillTaskRow, TaskGroupComparer);
                }
                else
                {
                    gridTasks.ClearGroups();
                    gridTasks.Rows.Clear();
                    foreach (QueuedPackageTask task in tasks)
                    {
                        DataGridViewRow row = gridTasks.Rows[gridTasks.Rows.Add()];
                        row.Tag = task;
                        FillTaskRow(row, task);
                    }
                }
                foreach (DataGridViewRow row in gridTasks.Rows)
                    if (row.Tag is QueuedPackageTask task) _taskRows[task.Id] = row;
            }
            else
            {
                foreach (QueuedPackageTask task in tasks)
                    if (_taskRows.TryGetValue(task.Id, out DataGridViewRow? row)) FillTaskRow(row, task);
            }

            if (targetId is not null)
            {
                foreach (DataGridViewRow row in gridTasks.Rows)
                {
                    if (row.Tag is not QueuedPackageTask candidate ||
                        !string.Equals(candidate.Id, targetId, StringComparison.Ordinal)) continue;
                    _suppressTaskSelection = true;
                    try
                    {
                        if (!row.Selected) row.Selected = true;
                        if (row.Index >= 0) gridTasks.CurrentCell = row.Cells[0];
                    }
                    finally
                    {
                        _suppressTaskSelection = false;
                    }
                    // Scroll to the newly started/queued task, otherwise restore the previous scroll
                    // offset so scrolling through history is not interrupted.
                    if (scrollToTarget && row.Index >= 0)
                        gridTasks.FirstDisplayedScrollingRowIndex = row.Index;
                    else if (scrollRow >= 0 && scrollRow < gridTasks.Rows.Count)
                        gridTasks.FirstDisplayedScrollingRowIndex = scrollRow;
                    break;
                }
            }
            else if (rebuild && scrollRow >= 0 && scrollRow < gridTasks.Rows.Count)
            {
                gridTasks.FirstDisplayedScrollingRowIndex = scrollRow;
            }
        }
        finally
        {
            gridTasks.ResumeLayout();
        }

        _lastFollowedTaskId = followId;
        if (pendingSelectId is not null &&
            string.Equals(pendingSelectId, targetId, StringComparison.Ordinal))
            _pendingSelectTaskId = null;
        UpdateTaskSummary();
        UpdateTaskDetails();
    }

    private void FillTaskRow(DataGridViewRow row, QueuedPackageTask task)
    {
        row.Cells[0].Value = task.SourcePath.Length > 0 ? Path.GetFileName(task.SourcePath) : task.DisplayName;
        row.Cells[1].Value = task.Operation.Length > 0 ? task.Operation : task.Type;
        row.Cells[2].Value = task.FormatRoute;
        row.Cells[3].Value = StatusText(task.Status);
        // Waiting tasks show their queue position; active/terminal tasks show their last stage.
        row.Cells[4].Value = task.Status == PackageTaskStatus.Queued ? QueuePositionText(task) : StageText(task);
        row.Cells[5].Value = ProgressText(task);
        row.Cells[6].Value = ElapsedText(task);
        Color? tint = task.Status switch
        {
            PackageTaskStatus.Running => Color.FromArgb(45, 74, 110),
            PackageTaskStatus.Cancelling => Color.FromArgb(120, 80, 40),
            PackageTaskStatus.Failed or PackageTaskStatus.Interrupted => Color.FromArgb(90, 45, 45),
            _ => null
        };
        if (tint is { } color)
        {
            row.DefaultCellStyle.BackColor = color;
            row.DefaultCellStyle.ForeColor = Color.FromArgb(232, 232, 232);
        }
    }

    private void searchTasks_SearchTextChanged(object? sender, EventArgs e) => RefreshTaskGrid();

    private bool MatchesTaskFilter(QueuedPackageTask task)
    {
        if (!MatchesTaskStatusFilter(task)) return false;
        string filter = searchTasks.SearchText.Trim();
        if (filter.Length == 0) return true;
        return task.DisplayName.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
               task.Operation.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
               task.Type.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
               !string.IsNullOrEmpty(task.SourcePath) &&
                   task.SourcePath.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
               !string.IsNullOrEmpty(task.OutputPath) &&
                   task.OutputPath.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
    }

    private void btnTaskToggleDetails_Click(object? sender, EventArgs e)
    {
        _settings.TaskDetailsCollapsed = !_settings.TaskDetailsCollapsed;
        ApplyTaskPanelSizes();
        UpdateDetailsToggleText();
        SaveSettingsQuietly();
    }

    private void UpdateDetailsToggleText() =>
        btnTaskToggleDetails.Text = _settings.TaskDetailsCollapsed ? "List \u25B4" : "Details \u25BE";

    private void cboTaskFilter_SelectedIndexChanged(object? sender, EventArgs e) => RefreshTaskGrid();

    /// <summary>Applies the status filter (All / Active / Needs attention / Finished).</summary>
    private bool MatchesTaskStatusFilter(QueuedPackageTask task) => cboTaskFilter.SelectedIndex switch
    {
        1 => task.Status is PackageTaskStatus.Queued or PackageTaskStatus.Running or PackageTaskStatus.Cancelling,
        2 => task.Status is PackageTaskStatus.Failed or PackageTaskStatus.Interrupted,
        3 => task.Status is PackageTaskStatus.Completed or PackageTaskStatus.Cancelled,
        _ => true
    };

    /// <summary>Restores the remembered task list/details split and applies it when the tab is shown.</summary>
    /// <summary>Height the Task Details pane needs to show its progress rows without clipping.</summary>
    private const int MinTaskDetailsHeight = 250;

    private void InitializeTasksLayout()
    {
        lblTaskStage.Font = new Font(lblTaskStage.Font, FontStyle.Bold);
        factsTask.OpenRequested += (_, path) => OpenTaskFactPath(path);
        cboTaskFilter.Items.Clear();
        cboTaskFilter.Items.AddRange(["All", "Active", "Needs attention", "Finished"]);
        cboTaskFilter.SelectedIndex = 0;
        UpdateDetailsToggleText();
        ApplyTaskPanelSizes();
        // The splitter has no resize event here, so re-apply when the tab is entered and capture the
        // current size on save (see SaveSettingsQuietly).
        tabTasks.Enter += (_, _) => ApplyTaskPanelSizes();
    }

    /// <summary>
    /// Applies the remembered split. Collapsing removes the details pane so the list uses the full
    /// height (rather than squeezing the details into a broken strip); expanding re-adds it.
    /// </summary>
    private void ApplyTaskPanelSizes()
    {
        bool present = splitTasks.Panels.Contains(splitTasksPane2);
        if (_settings.TaskDetailsCollapsed)
        {
            if (present) splitTasks.RemovePanel(splitTasksPane2);
            return;
        }

        if (!present)
        {
            splitTasks.AddPanel(splitTasksPane2);
            splitTasks.SetPanelSize(0, Math.Max(100, _settings.TaskSplitterDistance));
            splitTasks.SetPanelSize(1, 100);
        }

        int height = splitTasks.Height;
        if (height > 0 && _settings.TaskSplitterDistance > 0)
            splitTasks.SetPanelSize(0, Math.Clamp(_settings.TaskSplitterDistance, 60,
                Math.Max(60, height - MinTaskDetailsHeight)));
    }

    /// <summary>1-based position among the waiting tasks, so a held queue is understandable.</summary>
    private string QueuePositionText(QueuedPackageTask task)
    {
        int position = 0;
        int index = 0;
        foreach (QueuedPackageTask candidate in _taskQueue.Tasks)
        {
            if (candidate.Status != PackageTaskStatus.Queued) continue;
            index++;
            if (ReferenceEquals(candidate, task)) { position = index; break; }
        }
        return position > 0 ? $"Queued #{position}" : "Queued";
    }

    private void UpdateTaskSummary()
    {
        IReadOnlyList<QueuedPackageTask> all = _taskQueue.Tasks;
        if (all.Count == 0)
        {
            lblTaskSummary.Text = "No tasks yet. Start an operation from Image Tools or the Library.";
            return;
        }
        IReadOnlyList<QueuedPackageTask> tasks = all.Where(MatchesTaskFilter).ToArray();
        if (tasks.Count == 0)
        {
            lblTaskSummary.Text = "No tasks match this filter.";
            return;
        }
        int running = tasks.Count(task => task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling);
        int waiting = tasks.Count(task => task.Status == PackageTaskStatus.Queued);
        int attention = tasks.Count(task => task.Status is PackageTaskStatus.Failed or PackageTaskStatus.Interrupted);
        string held = !_taskQueue.AutoStart && waiting > 0 ? "   \u00B7   queue held" : string.Empty;
        lblTaskSummary.Text = $"{running} running   \u00B7   {waiting} waiting   \u00B7   {attention} needs attention{held}";
    }

    /// <summary>
    /// Fills the Task Details panel. Layout, top to bottom:
    /// headline ("Running · step 2 of 6: Inner image") with elapsed / time left on the right;
    /// "Overall" bar (whole task, weighted by how long each step usually takes); a bar for the
    /// current step, captioned with that step's name; the step strip
    /// ("✓ Read source › ● Inner image › ○ NAPS …"); what the builder is doing right now; then the
    /// task's source/output facts and its result. Single-step tasks hide the overall bar and strip.
    /// </summary>
    private void UpdateTaskDetails()
    {
        UpdateTaskControls();
        QueuedPackageTask? task = SelectedTask();
        if (task is null)
        {
            lblTaskStage.Text = "No task selected.";
            lblTaskTiming.Text = string.Empty;
            SetMultiStepRowsVisible(true);
            lblTaskCurrentCaption.Text = "Current step";
            SetTaskBar(barTaskOverall, 0d, marquee: false);
            SetTaskBar(barTaskCurrent, 0d, marquee: false);
            stripTaskSteps.Clear();
            lblTaskMessage.Text = string.Empty;
            factsTask.Clear();
            lblTaskResult.Text = string.Empty;
            return;
        }

        PackageTaskProgress progress = task.Progress;
        bool active = task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling;
        bool idle = IsTaskIdle(task);
        // A step that already reported a percentage keeps its bar while waiting for the next report;
        // only a step with nothing measured yet (or an explicitly open-ended one) animates.
        bool measured = progress.OperationPercent > 0d;
        bool unmeasured = active && (progress.Indeterminate || (idle && !measured));

        string[] steps = task.StagePlan.Select(stage => stage.Name).ToArray();
        bool multiStep = steps.Length > 1;
        int stepIndex = multiStep ? CurrentStepIndex(task) : -1;
        string stepName = multiStep && stepIndex >= 0
            ? steps[Math.Min(stepIndex, steps.Length - 1)]
            : FirstNonEmpty(progress.Stage, task.Operation, task.DisplayName);

        lblTaskStage.Text = HeadlineText(task, steps.Length, stepIndex, stepName);
        lblTaskTiming.Text = TimingText(task);

        SetMultiStepRowsVisible(multiStep);
        if (multiStep)
        {
            double overall = TaskPercent(task);
            SetTaskBar(barTaskOverall, task.Status == PackageTaskStatus.Queued ? 0d : overall,
                marquee: unmeasured && overall <= 0d);
            stripTaskSteps.SetSteps(steps, StripIndex(task, stepIndex, steps.Length), StripState(task));
        }
        else
        {
            stripTaskSteps.Clear();
        }

        lblTaskCurrentCaption.Text = multiStep ? stepName : "Progress";
        double stepFraction = task.Status switch
        {
            PackageTaskStatus.Completed => 1d,
            PackageTaskStatus.Queued => 0d,
            _ => progress.OperationPercent
        };
        SetTaskBar(barTaskCurrent, stepFraction, marquee: unmeasured);

        lblTaskMessage.Text = ActivityText(task, idle, measured);
        (IReadOnlyList<TaskFact> leftFacts, IReadOnlyList<TaskFact> rightFacts) = TaskFacts(task);
        factsTask.SetFacts(leftFacts, rightFacts);
        lblTaskResult.Text = ResultText(task);
    }

    /// <summary>Shows or hides the Overall bar and the step strip (single-step tasks need neither).</summary>
    private void SetMultiStepRowsVisible(bool visible)
    {
        float height = visible ? 22F : 0F;
        if (taskDetailLayout.RowStyles[1].Height == height && barTaskOverall.Visible == visible) return;
        taskDetailLayout.SuspendLayout();
        taskDetailLayout.RowStyles[1].Height = height;
        taskDetailLayout.RowStyles[3].Height = height;
        lblTaskOverallCaption.Visible = visible;
        barTaskOverall.Visible = visible;
        stripTaskSteps.Visible = visible;
        taskDetailLayout.ResumeLayout(true);
    }

    private static void SetTaskBar(DarkUI.Controls.DarkProgressBar bar, double fraction, bool marquee)
    {
        if (marquee)
        {
            if (bar.Style != ProgressBarStyle.Marquee) bar.Style = ProgressBarStyle.Marquee;
            bar.MarqueeAnimationSpeed = 30;
            return;
        }
        bar.MarqueeAnimationSpeed = 0;
        if (bar.Style != ProgressBarStyle.Blocks) bar.Style = ProgressBarStyle.Blocks;
        bar.Value = Math.Clamp((int)Math.Round(fraction * 100d), bar.Minimum, bar.Maximum);
    }

    /// <summary>
    /// The plan step the task is on, or stopped at: 0-based, equal to the plan length once every
    /// step is done, -1 when not started or unknown. A running task's reports carry the step; a task
    /// restored from an earlier session only kept its last stage name, which is matched to the plan.
    /// </summary>
    private static int CurrentStepIndex(QueuedPackageTask task)
    {
        PackageTaskStage[] plan = task.StagePlan;
        PackageTaskProgress progress = task.Progress;
        if (task.Status == PackageTaskStatus.Completed) return plan.Length;
        if (task.Status == PackageTaskStatus.Queued) return -1;
        if (progress.TotalSteps == plan.Length && progress.TotalSteps > 0)
            return Math.Clamp(progress.Step, 0, plan.Length);
        if (!string.IsNullOrWhiteSpace(progress.Stage))
        {
            for (int i = plan.Length - 1; i >= 0; i--)
            {
                foreach (string keyword in plan[i].Keywords)
                {
                    if (progress.Stage.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return i;
                }
            }
        }
        // Running but nothing reported yet: the first step is under way.
        return task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling ? 0 : -1;
    }

    private static int StripIndex(QueuedPackageTask task, int stepIndex, int stepCount) => task.Status switch
    {
        PackageTaskStatus.Completed => stepCount,
        PackageTaskStatus.Queued => -1,
        _ => stepIndex
    };

    private static TaskStepState StripState(QueuedPackageTask task) => task.Status switch
    {
        PackageTaskStatus.Failed => TaskStepState.Failed,
        PackageTaskStatus.Cancelled or PackageTaskStatus.Cancelling or PackageTaskStatus.Interrupted => TaskStepState.Stopped,
        _ => TaskStepState.Current
    };

    /// <summary>One line saying what is happening, e.g. "Running  ·  step 2 of 6: Inner image".</summary>
    private string HeadlineText(QueuedPackageTask task, int stepCount, int stepIndex, string stepName)
    {
        const string dot = "  \u00B7  ";
        string where = stepCount > 1 && stepIndex >= 0 && stepIndex < stepCount
            ? $"step {stepIndex + 1} of {stepCount}: {stepName}"
            : stepName;
        bool known = stepCount <= 1 || (stepIndex >= 0 && stepIndex < stepCount);
        return task.Status switch
        {
            PackageTaskStatus.Queued => QueuePositionText(task) +
                (_taskQueue.AutoStart ? dot + "waiting to start" : dot + "the queue is held"),
            PackageTaskStatus.Running => "Running" + dot + where,
            PackageTaskStatus.Cancelling => "Cancelling" + dot + where,
            PackageTaskStatus.Completed => stepCount > 1 ? $"Completed{dot}all {stepCount} steps done" : "Completed",
            PackageTaskStatus.Failed => "Failed" + (known ? dot + "at " + where : string.Empty),
            PackageTaskStatus.Cancelled => "Cancelled" + (known ? dot + "at " + where : string.Empty),
            PackageTaskStatus.Interrupted => "Interrupted" + (known ? dot + "at " + where : string.Empty) +
                dot + "retry to run it again",
            _ => StatusText(task.Status)
        };
    }

    /// <summary>Right side of the headline: elapsed and time left while running, total time after.</summary>
    private static string TimingText(QueuedPackageTask task)
    {
        const string dot = "  \u00B7  ";
        switch (task.Status)
        {
            case PackageTaskStatus.Queued:
                return string.Empty;
            case PackageTaskStatus.Running:
                string elapsed = "Elapsed " + ElapsedText(task);
                return EtaText(task) is { } eta ? elapsed + dot + eta : elapsed + dot + "estimating time left\u2026";
            case PackageTaskStatus.Cancelling:
                return "Elapsed " + ElapsedText(task);
            default:
                return task.StartedUtc is null ? string.Empty : "Took " + ElapsedText(task);
        }
    }

    /// <summary>
    /// What the builder is doing right now (its own detail text, e.g. "20,000 files scanned"), or why
    /// the bar is not moving. The queue's "Starting…" is dropped as soon as real progress arrives.
    /// Finished tasks show only a failure message here; the result line covers the rest.
    /// </summary>
    private static string ActivityText(QueuedPackageTask task, bool idle, bool measured)
    {
        PackageTaskProgress progress = task.Progress;
        switch (task.Status)
        {
            case PackageTaskStatus.Failed:
                return task.Message;
            case PackageTaskStatus.Cancelling:
                return "Cancelling\u2026 waiting for the current operation to stop.";
            case PackageTaskStatus.Running:
                break;
            default:
                return string.Empty;
        }

        // A task that has not reported yet carries a default snapshot whose strings are null.
        string detail = (progress.CurrentFile ?? string.Empty).Trim();
        if (detail.Length == 0 && string.IsNullOrWhiteSpace(progress.Stage)) detail = task.Message ?? string.Empty;
        if (idle)
        {
            TimeSpan quiet = DateTime.UtcNow - (task.LastProgressUtc ?? task.StartedUtc ?? task.CreatedUtc);
            string note = measured
                ? $"Still working; last progress update {FormatDuration(quiet)} ago."
                : "Working\u2026 this step has not reported progress yet.";
            detail = detail.Length > 0 ? detail + "  \u00B7  " + note : note;
        }
        return detail;
    }

    /// <summary>
    /// The task's fixed facts, in two columns. Left: the paths (each opens in Explorer when
    /// clicked). Right: what the task does, the builder, and when it ran.
    /// </summary>
    private static (IReadOnlyList<TaskFact> Left, IReadOnlyList<TaskFact> Right) TaskFacts(QueuedPackageTask task)
    {
        const string dot = "  \u00B7  ";
        var left = new List<TaskFact>();
        if (task.SourcePath.Length > 0) left.Add(new TaskFact("Source", task.SourcePath, task.SourcePath));
        if (task.OutputPath.Length > 0) left.Add(new TaskFact("Output", task.OutputPath, task.OutputPath));
        if (ScratchPathFor(task) is { } workingDirectory)
            left.Add(new TaskFact("Working directory", workingDirectory, workingDirectory));

        var right = new List<TaskFact>();
        string route = task.SourceFormat.Length > 0 && task.TargetFormat.Length > 0
            ? $"{task.SourceFormat} \u2192 {task.TargetFormat}"
            : string.Empty;
        string what = task.Operation.Length > 0 && route.Length > 0
            ? task.Operation + dot + route
            : FirstNonEmpty(task.Operation, route, task.DisplayName);
        right.Add(new TaskFact("Task", what));
        string backend = Get(ReadPayload(task.PersistencePayload), "backend");
        if (backend.Length > 0)
        {
            right.Add(new TaskFact("Builder", BackendRegistry.Get(backend).DisplayName, Tooltip:
                "The builder chosen for this task. If it cannot lay out a title, the build switches to " +
                "ProsperoPkgTool and says so in the log."));
        }
        else if (task.TargetQualifier.Length > 0)
        {
            right.Add(new TaskFact("Using", task.TargetQualifier));
        }
        string attempt = task.Attempts > 1 ? dot + $"attempt {task.Attempts}" : string.Empty;
        if (task.StartedUtc is { } started)
        {
            right.Add(task.CompletedUtc is { } ended
                ? new TaskFact("Ran", ClockText(started) + " \u2013 " + ClockText(ended) + attempt)
                : new TaskFact("Started", ClockText(started) + attempt));
        }
        else
        {
            right.Add(new TaskFact("Added", ClockText(task.CreatedUtc)));
        }
        return (left, right);
    }

    /// <summary>Local time of day, with the date when it is not today.</summary>
    private static string ClockText(DateTime utc)
    {
        DateTime local = utc.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm:ss") : local.ToString("d MMM HH:mm:ss");
    }

    /// <summary>
    /// Opens a path from the task facts. An output that does not exist yet opens its folder instead,
    /// so the link is still useful while the build runs.
    /// </summary>
    private static void OpenTaskFactPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path) &&
            Path.GetDirectoryName(path) is { Length: > 0 } folder && Directory.Exists(folder))
        {
            path = folder;
        }
        RevealPath(path, "Open");
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    /// <summary>
    /// The concrete outcome: what actually happened, whether an output exists, and (on failure or
    /// cancellation) the stage reached. An existing output path alone is not proof this attempt made it.
    /// </summary>
    private static string ResultText(QueuedPackageTask task)
    {
        string output = task.OutputPath;
        bool hasOutput = output.Length > 0 && (File.Exists(output) || Directory.Exists(output));
        string stage = string.IsNullOrWhiteSpace(task.Progress.Stage) ? string.Empty : $" at {task.Progress.Stage}";
        string counts = CountsText(task.Progress);
        return task.Status switch
        {
            PackageTaskStatus.Completed => hasOutput
                ? "Result: completed - output " + output + counts
                : "Result: completed" + counts + " (no output path recorded).",
            PackageTaskStatus.Failed => $"Result: failed{stage} - {task.Message}",
            PackageTaskStatus.Cancelled => "Result: cancelled" + stage + (hasOutput ? " - partial output " + output : "."),
            PackageTaskStatus.Interrupted => "Result: interrupted by a previous shutdown; retry to run it again.",
            PackageTaskStatus.Cancelling => "Result: cancelling - waiting for the operation to stop.",
            PackageTaskStatus.Running => "Result: in progress.",
            _ => "Result: waiting in the queue."
        };
    }

    /// <summary>Measured counters from the last progress report, e.g. "12/500 items, 3.2/8.0 GiB".</summary>
    private static string CountsText(PackageTaskProgress progress)
    {
        var parts = new List<string>();
        if (progress.CurrentItem > 0 || progress.TotalItems > 0)
            parts.Add(progress.TotalItems > 0
                ? $"{progress.CurrentItem:N0}/{progress.TotalItems:N0} items"
                : $"{progress.CurrentItem:N0} items");
        if (progress.TotalBytes > 0)
            parts.Add($"{FormatBytes(progress.CurrentBytes)}/{FormatBytes(progress.TotalBytes)}");
        return parts.Count > 0 ? " (" + string.Join(", ", parts) + ")" : string.Empty;
    }

    private void btnTaskDiagnostic_Click(object? sender, EventArgs e)
    {
        if (SelectedTask() is not { } task) return;
        string report = BuildTaskReport(task);
        CopyText(report);
        // Show the whole report in a scrollable window; the clipboard copy is a convenience, not the
        // only way to read it. Export Report... still saves it to disk.
        ShowTextReport("Task diagnostic", report);
    }

    private static bool IsTaskIdle(QueuedPackageTask task) =>
        (task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling) &&
        DateTime.UtcNow - (task.LastProgressUtc ?? task.StartedUtc ?? task.CreatedUtc) >= TaskIdleThreshold;

    private static double TaskPercent(QueuedPackageTask task) => task.Status == PackageTaskStatus.Completed
        ? 1d
        : task.Progress.TaskPercent;

    /// <summary>The working directory captured by a build/conversion, or null when the task does not use one.</summary>
    private static string? ScratchPathFor(QueuedPackageTask task)
    {
        if (task.Type != PackageTaskTypes.ImageBuildPackage && task.Type != PackageTaskTypes.ImageConvert)
            return null;
        Dictionary<string, string> fields = ReadPayload(task.PersistencePayload);
        if (fields.Count == 0) return null;
        string key = task.Type == PackageTaskTypes.ImageBuildPackage ? "temp" : "workspace";
        string value = Get(fields, key);
        return value.Length > 0 ? value : Path.GetTempPath();
    }

    /// <summary>
    /// The Stage column is cleared once a task finishes; the last stage is kept on the task itself so
    /// the detail panel and diagnostic report can still show where a failure stopped.
    /// </summary>
    private static string StageText(QueuedPackageTask task)
    {
        if (task.IsTerminal || string.IsNullOrWhiteSpace(task.Progress.Stage)) return string.Empty;
        return task.Progress.Stage + (task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling
            ? "\u2026"
            : string.Empty);
    }

    private static string ElapsedText(QueuedPackageTask task)
    {
        DateTime? start = task.StartedUtc ?? (task.Status == PackageTaskStatus.Queued ? null : task.CreatedUtc);
        if (start is null) return "-";
        DateTime end = task.CompletedUtc ?? DateTime.UtcNow;
        return FormatDuration(end - start.Value);
    }

    private static string? EtaText(QueuedPackageTask task)
    {
        if (task.Status != PackageTaskStatus.Running || task.StartedUtc is null) return null;
        if (task.Progress.Indeterminate) return null;
        double percent = task.Progress.TaskPercent;
        if (percent is <= 0.03d or >= 0.999d) return null;
        TimeSpan elapsed = DateTime.UtcNow - task.StartedUtc.Value;
        double totalSeconds = elapsed.TotalSeconds / percent;
        // Approximate only, and only while a measured fraction exists.
        return "~" + FormatDuration(TimeSpan.FromSeconds(Math.Max(0d, totalSeconds - elapsed.TotalSeconds))) + " left";
    }

    private static string FormatDuration(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1d
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : value.TotalMinutes >= 1d
                ? $"{value.Minutes:00}:{value.Seconds:00}"
                : $"{value.Seconds}s";
    }

    private static readonly IComparer<object> TaskGroupComparer = Comparer<object>.Create(
        (left, right) => TaskGroupOrder(left as string).CompareTo(TaskGroupOrder(right as string)));

    private static int TaskGroupOrder(string? status) => status switch
    {
        "Running" => 0,
        "Cancelling" => 1,
        "Queued" => 2,
        "Failed" => 3,
        "Interrupted" => 4,
        "Completed" => 5,
        "Cancelled" => 6,
        _ => 7
    };

    private QueuedPackageTask? SelectedTask()
    {
        DataGridViewRow? row = gridTasks.CurrentRow;
        if (row is null || gridTasks.IsGroupRow(row)) return null;
        return row.Tag as QueuedPackageTask;
    }

    private void CancelSelectedTask()
    {
        if (SelectedTask() is { } task) _taskQueue.Cancel(task.Id);
        RefreshTaskGrid();
    }

    private void RetrySelectedTask()
    {
        if (SelectedTask() is { } task) _taskQueue.Retry(task.Id);
        RefreshTaskGrid();
    }

    private void RemoveSelectedTask()
    {
        if (SelectedTask() is { } task) _taskQueue.Remove(task.Id);
        RefreshTaskGrid();
    }

    private void OpenSelectedTaskOutput()
    {
        if (SelectedTask() is not { } task) return;
        string output = task.OutputPath;
        try
        {
            // Show output opens the task's actual output only; it never falls back to the source.
            if (File.Exists(output))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{output}\"") { UseShellExecute = true });
            else if (Directory.Exists(output))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{output}\"") { UseShellExecute = true });
            else
                AppDialog.ShowInformation("This task has no existing output to open.", "PS5 PKG Tool");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or ArgumentException)
        {
            AppDialog.ShowError(ex.Message, "Open task output");
        }
    }

    /// <summary>Reveals the task's source (separate from Show output).</summary>
    private void btnTaskShowSource_Click(object? sender, EventArgs e)
    {
        if (SelectedTask() is not { } task) return;
        RevealPath(task.SourcePath, "Show source");
    }

    private void btnTaskScratch_Click(object? sender, EventArgs e)
    {
        if (SelectedTask() is not { } task || ScratchPathFor(task) is not { } scratch) return;
        RevealPath(scratch, "Open working directory");
    }

    private void btnTaskReport_Click(object? sender, EventArgs e)
    {
        if (SelectedTask() is not { } task) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "Text report (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = "task-report-" + task.Id[..Math.Min(8, task.Id.Length)] + ".txt"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dialog.FileName, BuildTaskReport(task));
            statusLabel.Text = "Exported " + Path.GetFileName(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDialog.ShowError(ex.Message, "Export task report");
        }
    }

    private static void RevealPath(string path, string title)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                AppDialog.ShowInformation("The path does not exist: " + path, title);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or ArgumentException)
        {
            AppDialog.ShowError(ex.Message, title);
        }
    }

    /// <summary>
    /// A self-contained text report for one task: identity, state, timings, stage, failure and the
    /// captured configuration with secrets masked. Secrets are never exported verbatim.
    /// </summary>
    private string BuildTaskReport(QueuedPackageTask task)
    {
        var report = new System.Text.StringBuilder();
        report.AppendLine("PS5 PKG Tool - task report");
        report.AppendLine("Generated (local): " + DateTime.Now.ToString("u"));
        report.AppendLine();
        report.AppendLine("Task: " + task.DisplayName);
        report.AppendLine("Task id: " + task.Id);
        report.AppendLine("Operation: " + (task.Operation.Length > 0 ? task.Operation : task.Type));
        report.AppendLine("State: " + StatusText(task.Status));
        if (task.Message.Length > 0) report.AppendLine("Message: " + task.Message);
        if (!string.IsNullOrWhiteSpace(task.Progress.Stage)) report.AppendLine("Last stage: " + task.Progress.Stage);
        if (task.Attempts > 0) report.AppendLine("Attempts: " + task.Attempts);
        report.AppendLine("Created: " + task.CreatedUtc.ToLocalTime().ToString("u"));
        if (task.StartedUtc is { } started) report.AppendLine("Started: " + started.ToLocalTime().ToString("u"));
        if (task.CompletedUtc is { } completed) report.AppendLine("Ended: " + completed.ToLocalTime().ToString("u"));
        if (task.FormatRoute.Length > 0) report.AppendLine("Route: " + task.FormatRoute);
        report.AppendLine("Source: " + task.SourcePath);
        if (task.OutputPath.Length > 0) report.AppendLine("Output: " + task.OutputPath);
        if (ScratchPathFor(task) is { } scratch) report.AppendLine("Working directory: " + scratch);

        Dictionary<string, string> fields = ReadPayload(task.PersistencePayload);
        if (fields.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("Configuration (secrets masked):");
            foreach (KeyValuePair<string, string> pair in
                     fields.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                report.AppendLine($"  {pair.Key} = {MaskSecret(pair.Key, pair.Value)}");
        }

        if (task.Failure is { } failure)
        {
            report.AppendLine();
            report.AppendLine("Failure:");
            report.AppendLine(failure.ToString());
        }

        // Task-filtered log lines, so one attempt can be isolated without the whole global log.
        LogEntry[] relevant = _logEntries.Where(entry => MatchesTaskLog(entry, task)).TakeLast(200).ToArray();
        if (relevant.Length > 0)
        {
            report.AppendLine();
            report.AppendLine($"Recent log lines for this task ({relevant.Length}):");
            foreach (LogEntry entry in relevant)
                report.AppendLine($"  {entry.Time:HH:mm:ss.fff} [{entry.Level}] {entry.Message}");
        }
        return report.ToString();
    }

    private static bool MatchesTaskLog(LogEntry entry, QueuedPackageTask task)
    {
        string source = Path.GetFileName(task.SourcePath);
        string output = Path.GetFileName(task.OutputPath);
        return (source.Length > 0 && entry.Message.Contains(source, StringComparison.OrdinalIgnoreCase)) ||
               (output.Length > 0 && entry.Message.Contains(output, StringComparison.OrdinalIgnoreCase));
    }

    private static string MaskSecret(string key, string value) =>
        key.Contains("passcode", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("key", StringComparison.OrdinalIgnoreCase)
            ? new string('*', Math.Min(value.Length, 8))
            : value;

    private void UpdateTaskControls()
    {
        IReadOnlyList<QueuedPackageTask> tasks = _taskQueue.Tasks;
        QueuedPackageTask? task = SelectedTask();
        bool busy = task is { Status: PackageTaskStatus.Running or PackageTaskStatus.Cancelling };

        btnTaskStart.Enabled = tasks.Any(candidate => candidate.Status == PackageTaskStatus.Queued);
        btnTaskCancel.Enabled = task is { Status: PackageTaskStatus.Queued or PackageTaskStatus.Running };
        btnTaskRetry.Enabled = task is
        {
            Status: PackageTaskStatus.Failed or PackageTaskStatus.Cancelled or PackageTaskStatus.Interrupted
        };
        btnTaskRemove.Enabled = task is not null && !busy;
        btnTaskOpen.Enabled = task is not null && task.OutputPath.Length > 0;
        btnTaskClear.Enabled = tasks.Any(candidate => candidate.Status == PackageTaskStatus.Completed);

        menuTaskStart.Enabled = btnTaskStart.Enabled;
        menuTaskCancel.Enabled = btnTaskCancel.Enabled;
        menuTaskRetry.Enabled = btnTaskRetry.Enabled;
        menuTaskRemove.Enabled = btnTaskRemove.Enabled;
        menuTaskOpen.Enabled = btnTaskOpen.Enabled;
        menuTaskShowSource.Enabled = task is not null && task.SourcePath.Length > 0;
        menuTaskScratch.Enabled = task is not null && ScratchPathFor(task) is not null;
        menuTaskReport.Enabled = task is not null;
        menuTaskClear.Enabled = btnTaskClear.Enabled;
    }

    private void contextTasks_Opening(object? sender, System.ComponentModel.CancelEventArgs e) => UpdateTaskControls();

    private void ShutdownTaskQueue()
    {
        _taskRefreshTimer.Stop();
        try { _taskQueue.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
    }

    private void CancelQueueTasks()
    {
        foreach (QueuedPackageTask task in _taskQueue.Tasks)
            if (task.Status is PackageTaskStatus.Running or PackageTaskStatus.Queued)
                _taskQueue.Cancel(task.Id);
    }

    private static string StatusText(PackageTaskStatus status) => status switch
    {
        PackageTaskStatus.Queued => "Queued",
        PackageTaskStatus.Running => "Running",
        PackageTaskStatus.Cancelling => "Cancelling",
        PackageTaskStatus.Completed => "Completed",
        PackageTaskStatus.Failed => "Failed",
        PackageTaskStatus.Cancelled => "Cancelled",
        PackageTaskStatus.Interrupted => "Interrupted",
        _ => status.ToString()
    };

    private static string ProgressText(QueuedPackageTask task) =>
        task.IsTerminal || task.Status == PackageTaskStatus.Queued
            ? StatusText(task.Status)
            : (task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling) &&
              (task.Progress.Indeterminate || (IsTaskIdle(task) && task.Progress.OperationPercent <= 0d))
                ? "working\u2026"
                : $"{TaskPercent(task) * 100d:N0}%";

    private static IProgress<SonyDebugPackageProgress> AdaptSonyPkgProgress(IProgress<PackageTaskProgress> target) =>
        new Progress<SonyDebugPackageProgress>(value => target.Report(new PackageTaskProgress(
            value.Stage, 0, 0, value.CompletedBytes, value.TotalBytes, 0, 0, value.CurrentPath, -1,
            value.TotalBytes == 0)));

    private static IProgress<FfpfscProgress> AdaptFfpfscProgress(IProgress<PackageTaskProgress> target) =>
        new Progress<FfpfscProgress>(value => target.Report(new PackageTaskProgress(
            value.Stage, 0, 0, value.BytesProcessed, value.TotalBytes, 0, 0, string.Empty)));

    private static IProgress<Ufs2Progress> AdaptUfs2Progress(IProgress<PackageTaskProgress> target) =>
        new Progress<Ufs2Progress>(value => target.Report(new PackageTaskProgress(
            value.Stage, 0, 0, value.BytesProcessed, value.TotalBytes,
            checked((int)Math.Min(value.Completed, int.MaxValue)),
            checked((int)Math.Min(value.Total, int.MaxValue)), value.Unit)));

    private static IProgress<SonyPackageExtractProgress> AdaptSonyExtractProgress(IProgress<PackageTaskProgress> target) =>
        new Progress<SonyPackageExtractProgress>(value => target.Report(new PackageTaskProgress(
            "Extracting", 0, 0, value.CompletedBytes, value.TotalBytes, 0, 0, value.CurrentPath)));

    // ---------------------------------------------------------------- persistence / resume

    private static string Payload(params (string Key, string? Value)[] fields)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string? value) in fields)
            if (value is not null) map[key] = value;
        return JsonSerializer.Serialize(map);
    }

    private static Dictionary<string, string> ReadPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(payload)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException) { return new Dictionary<string, string>(StringComparer.Ordinal); }
    }

    private static string Get(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out string? value) ? value : string.Empty;

    private static int GetInt(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out string? value) && int.TryParse(value, out int parsed) ? parsed : 0;

    private static bool GetBool(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out string? value) && bool.TryParse(value, out bool parsed) && parsed;

    private QueuedPackageTask? RebuildTask(PersistedPackageTask entry)
    {
        Dictionary<string, string> fields = ReadPayload(entry.Payload);
        Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? execute = entry.Type switch
        {
            PackageTaskTypes.SonyDebugPkg => RebuildSonyDebugPkg(fields),
            PackageTaskTypes.FfpfscFromDump => RebuildFfpfscFromDump(fields),
            PackageTaskTypes.FfpfscFromImage => RebuildFfpfscFromImage(fields),
            PackageTaskTypes.ExfatCreate => RebuildExfatCreate(fields),
            PackageTaskTypes.ExfatAmpr => RebuildExfatAmpr(fields),
            PackageTaskTypes.ExfatRepair => RebuildExfatRepair(fields),
            PackageTaskTypes.FfpkgCreate => RebuildFfpkgCreate(fields),
            PackageTaskTypes.FfpkgRebuild => RebuildFfpkgRebuild(fields),
            PackageTaskTypes.PackageExtract => RebuildExtract(fields),
            PackageTaskTypes.PackageVerify => RebuildPackageVerify(fields),
            PackageTaskTypes.ImageConvert => RebuildImageConvert(fields),
            PackageTaskTypes.ImageVerify => RebuildImageVerify(fields),
            PackageTaskTypes.ImageBuildPackage => RebuildImageBuildPackage(fields),
            _ => null
        };
        // Keep the record even when the operation cannot be rebuilt (for example a library move):
        // history must stay truthful and displayable, it simply is not rerunnable.
        var task = new QueuedPackageTask
        {
            Id = entry.Id,
            Type = entry.Type,
            DisplayName = entry.DisplayName,
            SourcePath = entry.SourcePath,
            OutputPath = entry.OutputPath,
            PersistencePayload = entry.Payload,
            Operation = entry.Operation,
            SourceFormat = entry.SourceFormat,
            TargetFormat = entry.TargetFormat,
            TargetQualifier = entry.TargetQualifier,
            StagePlan = PlanForType(entry.Type, fields),
            Execute = execute,
            CreatedUtc = entry.CreatedUtc == default ? DateTime.UtcNow : entry.CreatedUtc
        };
        task.Changed += TaskQueue_Changed;
        return task;
    }

    private static PackageTaskStage[] PlanForType(string type, Dictionary<string, string> fields) => type switch
    {
        PackageTaskTypes.ImageConvert => GetBool(fields, "package")
            ? PackageTaskPlans.ConvertPackage
            : PackageTaskPlans.ConvertImage,
        PackageTaskTypes.ImageBuildPackage => PackageTaskPlans.BuildPackageFor(Get(fields, "source")),
        PackageTaskTypes.ImageVerify => PackageTaskPlans.Verify,
        PackageTaskTypes.PackageExtract => PackageTaskPlans.Extract,
        PackageTaskTypes.PackageVerify => PackageTaskPlans.Verify,
        PackageTaskTypes.ExfatAmpr => PackageTaskPlans.Ampr,
        PackageTaskTypes.SonyDebugPkg => PackageTaskPlans.Build,
        PackageTaskTypes.FfpfscFromDump or PackageTaskTypes.FfpfscFromImage or PackageTaskTypes.ExfatCreate
            => PackageTaskPlans.BuildAndVerify,
        _ => PackageTaskPlans.Single
    };

    private static FfpfscBuildOptions FfpfscOptions(Dictionary<string, string> fields) => new()
    {
        OverwriteExisting = true,
        Compression = new PfscCompressionOptions
        {
            CompressionLevel = GetInt(fields, "level"),
            MinimumGainPercent = GetInt(fields, "gain")
        }
    };

    private static ExfatBuildOptions ExfatOptions(Dictionary<string, string> fields)
    {
        int cluster = GetInt(fields, "cluster");
        return new ExfatBuildOptions
        {
            ClusterSize = cluster > 0 ? cluster : null,
            GenerateAmprIndex = GetBool(fields, "ampr")
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildSonyDebugPkg(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        if (source.Length == 0 || output.Length == 0) return null;
        string contentId = Get(fields, "contentId");
        string passcode = Get(fields, "passcode");
        return (progress, token) => ProsperoDebugPackageBuilder.CreateFromDirectoryAsync(source, output,
            new ProsperoDebugPackageBuildOptions { ContentId = contentId, Passcode = passcode },
            AdaptSonyPkgProgress(progress), token);
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildFfpfscFromDump(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        if (source.Length == 0 || output.Length == 0) return null;
        FfpfscBuildOptions build = FfpfscOptions(fields);
        ExfatBuildOptions exfat = ExfatOptions(fields);
        return async (progress, token) =>
        {
            IProgress<FfpfscProgress> inner = AdaptFfpfscProgress(progress);
            await FfpfscImage.CreateFromDirectoryAsync(source, output, build, exfat, inner, token).ConfigureAwait(false);
            await FfpfscImage.VerifyAsync(output, progress: inner, cancellationToken: token).ConfigureAwait(false);
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildFfpfscFromImage(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        if (source.Length == 0 || output.Length == 0) return null;
        FfpfscBuildOptions build = FfpfscOptions(fields);
        return async (progress, token) =>
        {
            IProgress<FfpfscProgress> inner = AdaptFfpfscProgress(progress);
            await FfpfscImage.CreateFromImageAsync(source, output, build, inner, token).ConfigureAwait(false);
            FfpfscVerificationResult verification = await FfpfscImage.VerifyAsync(output, source, inner, token)
                .ConfigureAwait(false);
            if (verification.SourceMatches != true)
                throw new InvalidDataException("The completed FFPFSC image did not match the source image.");
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildImageConvert(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        string targetText = Get(fields, "target");
        if (source.Length == 0 || output.Length == 0 ||
            !Enum.TryParse(targetText, out Ps5ImageConversionTarget target))
            return null;
        bool overwrite = GetBool(fields, "overwrite");
        bool fromPackage = GetBool(fields, "package");
        string workspaceText = Get(fields, "workspace");
        string? workspace = workspaceText.Length > 0 ? workspaceText : null;
        return async (progress, token) =>
        {
            var bridge = new Progress<Ps5ImageConversionProgress>(value =>
                progress.Report(new PackageTaskProgress(value.Stage, 0, 0, value.Completed, value.Total, 0, 0,
                    string.Empty)));
            if (fromPackage)
                await SonyPackageImageConversion.ConvertAsync(source, output, target, overwrite, bridge, token,
                    tempDirectory: workspace).ConfigureAwait(false);
            else
                await Ps5ImageConversionService.ConvertAsync(source, output, target, overwrite, bridge, token,
                    tempDirectory: workspace).ConfigureAwait(false);
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildImageVerify(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string formatText = Get(fields, "format");
        if (source.Length == 0 || !Enum.TryParse(formatText, out Ps5ImageFormat format)) return null;
        return (progress, token) => VerifyImageAsync(source, format, token);
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildImageBuildPackage(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        string contentId = Get(fields, "contentId");
        string passcode = Get(fields, "passcode");
        if (source.Length == 0 || output.Length == 0 || contentId.Length == 0) return null;
        if (passcode.Length == 0) passcode = SonyDebugPackageCredentials.DefaultPasscode;
        bool overwrite = GetBool(fields, "overwrite");
        ulong? sdkVersionOverride = GetSdkOverride(fields);
        string tempText = Get(fields, "temp");
        string? tempDirectory = tempText.Length > 0 ? tempText : null;
        ImageBuildSettings settings = GetImageBuildSettings(fields);
        IPackageBackend backend = BackendRegistry.Get(Get(fields, "backend"));
        return (progress, token) => BuildPackageFromSourceAsync(source, output, contentId, passcode, overwrite,
            sdkVersionOverride, tempDirectory, settings, backend, progress, token);
    }

    private static ImageBuildSettings GetImageBuildSettings(Dictionary<string, string> fields)
    {
        Ps5InnerCompression compression = Enum.TryParse(Get(fields, "compression"), out Ps5InnerCompression parsed)
            ? parsed
            : Ps5InnerCompression.Auto;
        int krakenLevel = int.TryParse(Get(fields, "krakenLevel"), out int level) ? level : 7;
        int krakenThreads = int.TryParse(Get(fields, "krakenThreads"), out int threads) ? threads : 0;
        int playgo = int.TryParse(Get(fields, "playgo"), out int chunks) ? chunks : 1;
        string drm = Get(fields, "drm");
        bool deterministic = GetBool(fields, "deterministic");
        bool fakeSign = !fields.ContainsKey("fakeSign") || GetBool(fields, "fakeSign");
        bool rightSprx = !fields.ContainsKey("rightSprx") || GetBool(fields, "rightSprx");
        return new ImageBuildSettings(compression, krakenLevel, krakenThreads, playgo,
            drm.Length > 0 ? drm : null, deterministic, fakeSign, rightSprx);
    }

    private static ulong? GetSdkOverride(Dictionary<string, string> fields)
    {
        string value = Get(fields, "sdk");
        return value.Length > 0 && ulong.TryParse(value, System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out ulong parsed)
            ? parsed
            : null;
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildExfatCreate(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        if (source.Length == 0 || output.Length == 0) return null;
        ExfatBuildOptions options = ExfatOptions(fields);
        return async (progress, token) =>
        {
            IProgress<FfpfscProgress> inner = AdaptFfpfscProgress(progress);
            await ExfatImage.WriteDirectoryAsync(source, output, options, inner, token).ConfigureAwait(false);
            await ExfatImage.VerifyAsync(output, inner, token).ConfigureAwait(false);
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildExfatAmpr(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        if (source.Length == 0) return null;
        return (progress, token) => ExfatAmprPatcher.RefreshAsync(source, AdaptFfpfscProgress(progress), token);
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildExfatRepair(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        if (source.Length == 0) return null;
        return (progress, token) => ExfatImageMaintenance.RepairAsync(source, AdaptFfpfscProgress(progress), token);
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildFfpkgCreate(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        if (source.Length == 0 || output.Length == 0) return null;
        string titleId = Get(fields, "titleId");
        bool replacing = GetBool(fields, "replacing");
        string working = replacing
            ? output + "." + Guid.NewGuid().ToString("N") + ".replacement"
            : output;
        return async (progress, token) =>
        {
            try
            {
                await Ufs2Operations.CreateFromDirectoryAsync(source, working, titleId, AdaptUfs2Progress(progress), token)
                    .ConfigureAwait(false);
                if (replacing) File.Move(working, output, true);
            }
            catch
            {
                TryDeleteFile(working);
                throw;
            }
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildFfpkgRebuild(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        if (source.Length == 0) return null;
        return (progress, token) => Ufs2Operations.RebuildWithEditsAsync(source, static _ => { },
            AdaptUfs2Progress(progress), token);
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildExtract(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        string output = Get(fields, "output");
        string kind = Get(fields, "kind");
        string passcode = Get(fields, "passcode");
        string reference = Get(fields, "reference");
        if (source.Length == 0 || output.Length == 0) return null;
        return kind switch
        {
            "sony" => (progress, token) => ExtractBackend(Get(fields, "backend")).ExtractAsync(source, output,
                passcode, AdaptSonyExtractProgress(progress), token,
                reference.Length > 0 ? reference : null),
            "ffpfsc" => (progress, token) => FfpfscImage.ExtractAsync(source, output,
                AdaptFfpfscProgress(progress), token),
            "ffpkg" => (progress, token) => Ufs2Operations.ExtractAsync(source, output,
                AdaptUfs2Progress(progress), token),
            "exfat" => (progress, token) => ExfatImage.ExtractDirectoryAsync(source, output,
                AdaptFfpfscProgress(progress), token),
            _ => null
        };
    }

    private static Func<IProgress<PackageTaskProgress>, CancellationToken, Task>? RebuildPackageVerify(
        Dictionary<string, string> fields)
    {
        string source = Get(fields, "source");
        if (source.Length == 0) return null;
        string passcode = Get(fields, "passcode");
        if (passcode.Length == 0) passcode = SonyDebugPackageCredentials.DefaultPasscode;
        return (progress, token) =>
        {
            SonyDebugPackageBuilder.Validate(source, passcode);
            return Task.CompletedTask;
        };
    }
}