using System.Windows;
using System.Threading.Tasks;

namespace IpWidget
{
    public partial class App : System.Windows.Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Проверка обновлений в фоне (без блокировки интерфейса)
            Task.Run(async () => await CheckForUpdatesAsync());
        }

        private async Task CheckForUpdatesAsync()
        {
            try
            {
                await Task.Delay(5000); // Ждем 5 секунд после запуска

                var updateManager = new UpdateManager();
                if (await updateManager.CheckForUpdatesAsync())
                {
                    // Используем Dispatcher для показа MessageBox в UI потоке
                    await this.Dispatcher.InvokeAsync(async () =>
                    {
                        var result = System.Windows.MessageBox.Show(
                            "Доступна новая версия IP Widget!\n\nХотите обновить сейчас?",
                            "Обновление доступно",
                            System.Windows.MessageBoxButton.YesNo,
                            System.Windows.MessageBoxImage.Question);

                        if (result == System.Windows.MessageBoxResult.Yes)
                        {
                            await updateManager.DownloadAndUpdateAsync();
                        }
                    });
                }
            }
            catch
            {
                // Игнорируем ошибки при проверке обновлений
            }
        }
    }
}