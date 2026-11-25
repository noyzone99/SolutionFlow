using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell.Interop;
using SolutionRunner.ToolWindows.ViewModels;
using SolutionRunner.ToolWindows.Views;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SolutionRunner
{
    public class SolutionRunnerWindow : BaseToolWindow<SolutionRunnerWindow>
    {
        public override string GetTitle(int toolWindowId) => "Solution Runner";

        public override Type PaneType => typeof(Pane);

        public override async Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            var runner = await ((SolutionRunnerPackage)Package).GetRunnerAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var view = new SolutionRunnerWindowControl(runner, cancellationToken);
            if (!view.TryAttachFluentSearch(runner))
            {
                var factory = await VS.GetRequiredServiceAsync<SVsWindowSearchHostFactory, IVsWindowSearchHostFactory>();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                view.AttachSearch(factory, new ProjectSearch(runner));
            }
            return view;
        }

        [Guid("01c0a0fa-2ec0-4cb2-9b9c-8d8b9d0454f9")]
        internal class Pane : ToolkitToolWindowPane
        {
            public Pane()
            {
                BitmapImageMoniker = KnownMonikers.ToolWindow;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    ThreadHelper.JoinableTaskFactory.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        (Content as SolutionRunnerWindowControl)?.DetachSearch();
                    });
                }

                base.Dispose(disposing);
            }
        }

        private sealed class ProjectSearch(SolutionRunnerWindowControlViewModel runner) : IVsWindowSearch
        {
            private ProjectSearchTask activeSearch;

            public bool SearchEnabled => true;
            public Guid Category => typeof(Pane).GUID;
            public IVsEnumWindowSearchFilters SearchFiltersEnum => null;
            public IVsEnumWindowSearchOptions SearchOptionsEnum => null;
            public bool OnNavigationKeyDown(uint dwNavigationKey, uint dwModifiers) => false;

            public void ProvideSearchSettings(IVsUIDataSource pSearchSettings)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.PropertyNames.SearchStartType, (uint)VSSEARCHSTARTTYPE.SST_INSTANT);
                Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.PropertyNames.ControlMinWidth, 40u);
                Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.PropertyNames.ControlMaxWidth, 2048u);
            }

            public IVsSearchTask CreateSearch(uint dwCookie, IVsSearchQuery pSearchQuery, IVsSearchCallback pSearchCallback)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (pSearchQuery == null || pSearchCallback == null)
                    return null;

                return activeSearch = new ProjectSearchTask(dwCookie, pSearchQuery, pSearchCallback, this);
            }

            public void ClearSearch()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                activeSearch = null;
                runner.SearchText = string.Empty;
            }

            private uint ApplySearch(ProjectSearchTask task, string text)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (activeSearch != task)
                    return 0;

                runner.SearchText = text;
                return (uint)runner.FilteredProjects.Cast<object>().Count();
            }

            private sealed class ProjectSearchTask(uint cookie, IVsSearchQuery query, IVsSearchCallback callback, ProjectSearch search)
                : VsSearchTask(cookie, query, callback)
            {
                protected override void OnStartSearch()
                {
                    ThreadHelper.JoinableTaskFactory.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        SearchResults = search.ApplySearch(this, SearchQuery.SearchString);
                    });
                    base.OnStartSearch();
                }

                protected override void OnStopSearch()
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (search.activeSearch == this)
                        search.ClearSearch();

                    base.OnStopSearch();
                }
            }
        }
    }
}
