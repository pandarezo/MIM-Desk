using System;
using System.IO;
using System.Security.Cryptography;
using System.Windows;

namespace RemoteDesk
{
    public partial class MainWindow : Window
    {
        private readonly string settingsFolder =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteDesk");

        private string idFile = string.Empty;
        private string computerId = string.Empty;

        public MainWindow()
        {
            InitializeComponent();

            idFile = Path.Combine(settingsFolder, "computer.id");
            computerId = LoadOrCreateId();

            MyIdText.Text = computerId;
        }

        private string LoadOrCreateId()
        {
            Directory.CreateDirectory(settingsFolder);

            if (File.Exists(idFile))
            {
                string savedId = File.ReadAllText(idFile).Trim();

                if (savedId.Length == 9 &&
                    long.TryParse(savedId, out _))
                {
                    return savedId;
                }
            }

            string newId = RandomNumberGenerator
                .GetInt32(100_000_000, 1_000_000_000)
                .ToString();

            File.WriteAllText(idFile, newId);
            return newId;
        }

        private void CopyId_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(computerId);

            MessageBox.Show(
                "ID скопирован: " + computerId,
                "RemoteDesk",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }
}
