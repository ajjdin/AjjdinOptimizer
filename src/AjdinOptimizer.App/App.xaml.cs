using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace AjdinOptimizer.Gui
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // GTA formats use '.' decimals everywhere (XML, meta) - keep parsing culture independent
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            DispatcherUnhandledException += OnUnhandled;
            base.OnStartup(e);
        }

        private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show(e.Exception.ToString(), "Ajdin GTA Optimizer - greška", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }
    }
}
