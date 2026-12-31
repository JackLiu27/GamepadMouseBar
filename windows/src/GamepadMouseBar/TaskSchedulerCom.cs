using System.Reflection;
using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// The elevated startup task through the Task Scheduler COM API (Schedule.Service). Replaces
/// schtasks.exe, which security software (Huorong HIPS) blocks when we launch it: it exits -1 with no
/// output, so create, delete and even query all looked like failures. Create / delete of a
/// highest-privilege task need an elevated caller; query does not.
/// </summary>
internal static class TaskSchedulerCom
{
    public readonly record struct Result(bool Ok, int HResult, string Message)
    {
        public static readonly Result Success = new(true, 0, "");
    }

    /// <summary>Registers (or replaces) the task from <paramref name="xml"/>, using its InteractiveToken principal.</summary>
    public static Result Register(string xml) => Run("register", folder =>
    {
        // RegisterTask(path, xml, flags, userId, password, logonType, sddl): null -> VT_EMPTY.
        folder.RegisterTask(ElevatedStartupTask.TaskName, xml, ElevatedStartupTask.TaskCreateOrUpdate,
            null, null, ElevatedStartupTask.TaskLogonInteractiveToken, null);
        return true;
    }).Result;

    /// <summary>Deletes the task; a task that is already gone counts as success.</summary>
    public static Result Delete()
    {
        var r = Run("delete", folder => { folder.DeleteTask(ElevatedStartupTask.TaskName, 0); return true; }).Result;
        return !r.Ok && TaskSchedulerErrors.IsNotFound(r.HResult) ? Result.Success : r;
    }

    /// <summary>Whether the task exists. Errors other than "not found" are logged and read as not installed.</summary>
    public static bool Exists() => Query() ?? false;

    /// <summary>True / false when Task Scheduler answered; null when the query itself failed (logged).</summary>
    public static bool? Query()
    {
        var (r, found) = Run("query", folder =>
        {
            object? task = folder.GetTask(ElevatedStartupTask.TaskName);
            Release(task);
            return task != null;
        });
        if (r.Ok) return found;
        if (TaskSchedulerErrors.IsNotFound(r.HResult)) return false;
        Logger.Write("startup task: " + TaskSchedulerErrors.Describe("query", r.HResult, r.Message));
        return null;
    }

    static (Result Result, bool Value) Run(string operation, Func<dynamic, bool> body)
    {
        object? service = null, folder = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            service = Activator.CreateInstance(type)!;
            dynamic s = service;
            s.Connect();
            folder = s.GetFolder(ElevatedStartupTask.FolderPath);
            bool v = body(folder!);
            return (Result.Success, v);
        }
        catch (Exception ex)
        {
            var e = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            return (new Result(false, e.HResult, e.Message), false);
        }
        finally
        {
            Release(folder);
            Release(service);
        }
    }

    static void Release(object? o)
    {
        try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); }
        catch { /* best effort */ }
    }
}
