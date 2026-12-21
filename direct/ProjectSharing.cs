using System;
using System.Collections.Generic;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    // Owned by the Host UI thread. The editor may close while the desktop and
    // its project listener are still running.
    internal sealed class ProjectSharing : IDisposable
    {
        private static readonly IList<ProjectFiles> Empty = Array.AsReadOnly(new ProjectFiles[0]);
        public ProjectServer Server { get; private set; }
        public bool WithDesktop { get; private set; }
        public bool KeepAfterDesktop { get; private set; }
        public IList<ProjectFiles> Projects { get; private set; }
        public event Action Changed;

        public ProjectSharing()
        {
            Projects = Empty;
        }

        private void Notify()
        {
            if (Changed != null) Changed();
        }

        public void AddFolder(string path)
        {
            var grant = new ProjectFiles(path, true);
            var grants = new List<ProjectFiles>(Projects);
            ProjectFiles.CheckGrant(grants, grant);
            grants.Add(grant);
            SetProjects(grants);
        }

        public void SetProjects(List<ProjectFiles> next)
        {
            var snapshot = next.ToArray();
            if (Server != null) Server.ReplaceProjects(snapshot);
            Projects = Array.AsReadOnly(snapshot);
            Notify();
        }

        public void ForgetProjects()
        {
            if (Server == null) Projects = Empty;
        }

        public void ResetCode()
        {
            if (Server == null) return;
            Server.ReplaceProjects(Projects);
            Notify();
        }

        public void Start(LanSubnet local, bool withDesktop)
        {
            HostDesktop.RequireAvailable();
            if (WithDesktop) return;
            bool alreadySharing = Server != null;
            if (alreadySharing && Server.Stopped) throw new InvalidOperationException("项目共享已中断，请重新开启。");
            if (!alreadySharing)
            {
                if (!withDesktop && Projects.Count == 0) throw new InvalidOperationException("请至少添加一个项目。");
                Server = new ProjectServer(local, Projects);
            }
            WithDesktop = withDesktop;
            KeepAfterDesktop = withDesktop && alreadySharing;
            Notify();
        }

        public void SetKeepAfterDesktop(bool keep)
        {
            if (!WithDesktop || KeepAfterDesktop == keep) return;
            KeepAfterDesktop = keep;
            Notify();
        }

        public void EndDesktop()
        {
            if (!WithDesktop) return;
            if (!KeepAfterDesktop) { Stop(); return; }
            WithDesktop = KeepAfterDesktop = false;
            Notify();
        }

        public void Stop()
        {
            if (Server == null) return;
            Server.Dispose();
            Server = null;
            WithDesktop = KeepAfterDesktop = false;
            Notify();
        }

        public void Dispose() { Stop(); }
    }
}
