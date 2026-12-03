using System;
using System.Threading;
using System.Windows;
using SecondSeat.Core;

namespace SecondSeat
{
    public static class Program
    {
        private static Mutex _singleInstance;

        [STAThread]
        public static int Main()
        {
            // Shared map code (HaulCore) writes into 2nd|Seat's own folders and log.
            HaulCore.CoreConfig.AppFolderName = "2ndSeat";
            HaulCore.CoreConfig.UserAgent = "2ndSeat/" + AppInfo.Version.ToString(3);
            HaulCore.CoreConfig.Log = Log.Write;

            // Only one 2nd|Seat per PC: two would fight over the wheel.
            _singleInstance = new Mutex(true, @"Local\2ndSeat.SingleInstance", out bool isNew);
            if (!isNew)
            {
                MessageBox.Show("2nd|Seat is already running.", "2nd|Seat", MessageBoxButton.OK, MessageBoxImage.Information);
                return 0;
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (_, e) =>
            {
                Log.Write("Unhandled: " + e.Exception);
                MessageBox.Show("Something went wrong:\n\n" + e.Exception.Message, "2nd|Seat", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            return app.Run(new UI.MainWindow());
        }
    }
}
