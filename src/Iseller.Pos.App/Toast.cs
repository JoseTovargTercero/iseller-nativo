using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Iseller.Pos.App
{
    /// <summary>
    /// Aviso flotante que aparece arriba de la ventana activa y se cierra solo.
    /// Se usa para que el cajero vea por qué no se agregó un producto (ej. sin stock),
    /// sobre todo cuando el buscador está abierto y la barra inferior queda tapada.
    /// </summary>
    public static class Toast
    {
        public static void Mostrar(string mensaje, bool error = false)
        {
            Window dueno = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                           ?? Application.Current.MainWindow;
            if (dueno == null || string.IsNullOrWhiteSpace(mensaje))
            {
                return;
            }

            var texto = new TextBlock
            {
                Text = mensaje,
                Foreground = Brushes.White,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 520,
            };

            var contenido = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x1E, 0x24, 0x2B)),
                BorderBrush = new SolidColorBrush(error
                    ? Color.FromRgb(0xC0, 0x39, 0x2B)
                    : Color.FromRgb(0x00, 0xC0, 0xC4)),
                BorderThickness = new Thickness(1, 1, 1, 6),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18, 12, 18, 12),
                Child = texto,
            };

            var ventana = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                Topmost = true,
                Owner = dueno,
                Content = contenido,
            };

            ventana.Show();

            // Arriba y centrado sobre la ventana activa, lejos de los botones de agregar.
            ventana.Left = dueno.Left + (dueno.ActualWidth - ventana.ActualWidth) / 2;
            ventana.Top = dueno.Top + 64;

            var reloj = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(error ? 3500 : 2200) };
            reloj.Tick += (s, e) =>
            {
                reloj.Stop();
                ventana.Close();
            };
            reloj.Start();
        }
    }
}
