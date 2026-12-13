using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Iseller.Pos.Core.Datos;
using Iseller.Pos.Core.Imagenes;
using Iseller.Pos.Core.Modelos;
using Iseller.Pos.Core.Precios;

namespace Iseller.Pos.App
{
    /// <summary>
    /// Buscador modal del POS (equivalente al modal del POS web): el nombre del producto
    /// se ve completo y desde aquí se agrega al carrito.
    /// Si se abre con un código leído por el escáner, deja el producto a la vista y espera
    /// el Enter del cajero antes de agregarlo (los lectores baratos disparan dos veces).
    /// </summary>
    public partial class VentanaBusqueda : Window
    {
        private const int Maximo = 100;
        private const int MaximoMiniaturas = 40;

        private readonly CatalogoRepositorio _catalogo;
        private readonly ImagenCache _imagenes;
        private readonly CalculadoraPrecios _calculadora;
        private readonly Func<Producto, double, PreciosCalculados?, bool> _alAgregar;
        private readonly FiltroCatalogo _filtro;
        private readonly bool _puedeCodigoBarras;
        private readonly bool _cerrarAlAgregar;
        private readonly ObservableCollection<ProductoVista> _resultados = new ObservableCollection<ProductoVista>();

        // Precio especial vigente solo hasta agregar o volver a buscar.
        private readonly Dictionary<int, PreciosCalculados> _preciosEspeciales =
            new Dictionary<int, PreciosCalculados>();

        private DateTime _ultimoCambio = DateTime.MinValue;
        private int _largoAnterior;
        private int _caracteresRafaga;

        // Antiduplicado del lector: tras un escaneo se ignora el mismo código durante 2 s.
        private readonly DispatcherTimer _relojEscaneo = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };

        private string _ultimoEscaneo;
        private DateTime _bloqueoEscaneo = DateTime.MinValue;

        public VentanaBusqueda(CatalogoRepositorio catalogo, ImagenCache imagenes,
                               CalculadoraPrecios calculadora, Func<Producto, double, PreciosCalculados?, bool> alAgregar,
                               FiltroCatalogo filtro = FiltroCatalogo.Todos, string codigoInicial = null,
                               bool puedeCodigoBarras = true)
        {
            InitializeComponent();

            _catalogo = catalogo;
            _imagenes = imagenes;
            _calculadora = calculadora;
            _alAgregar = alAgregar;
            _filtro = filtro;
            _puedeCodigoBarras = puedeCodigoBarras;
            _cerrarAlAgregar = !string.IsNullOrWhiteSpace(codigoInicial);

            if (!_puedeCodigoBarras)
            {
                AvisoBusqueda.Visibility = Visibility.Visible;
                CampoBusqueda.ToolTip = "Buscar por nombre (los que tienen código se escanean)";
                TextoAyudaVacio.Text = "Los productos con código de barras se agregan con el lector.";
            }

            TablaResultados.ItemsSource = _resultados;
            new LectorBarras(this, CodigoLeido);

            _relojEscaneo.Tick += (s, e) =>
            {
                _relojEscaneo.Stop();
                RelojEscaneo.Visibility = Visibility.Collapsed;
            };

            if (_cerrarAlAgregar)
            {
                string codigo = codigoInicial.Trim();
                CampoBusqueda.Text = codigo;
                TextoEstado.Text = "Escaneado: " + codigo +
                                   " · Enter o AGREGAR para sumarlo al carrito.";
                // Solo el reloj: el bloqueo empieza al agregar, para que el Enter del cajero funcione.
                MostrarReloj();
            }

            Loaded += (s, e) =>
            {
                CampoBusqueda.Focus();
                CampoBusqueda.CaretIndex = CampoBusqueda.Text.Length;
            };
        }

        private void Barra_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void Cerrar_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void CampoBusqueda_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Un lector escribe el código en una ráfaga (< 90 ms entre teclas); una
            // persona tarda más. Se usa para dejar pasar el escaneo aunque el foco
            // esté en el campo y el usuario no tenga permiso de búsqueda escrita.
            int largo = CampoBusqueda.Text.Length;
            int delta = largo - _largoAnterior;
            _largoAnterior = largo;
            if (delta > 0)
            {
                bool rapido = (DateTime.Now - _ultimoCambio).TotalMilliseconds <= 90;
                if (delta > 2)
                {
                    // Pegado de golpe (Ctrl+V): no cuenta como escaneo.
                    _caracteresRafaga = 0;
                }
                else
                {
                    _caracteresRafaga = rapido ? _caracteresRafaga + delta : delta;
                }
            }
            _ultimoCambio = DateTime.Now;

            Buscar(CampoBusqueda.Text);
        }

        private void CampoBusqueda_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key != Key.Enter)
            {
                return;
            }

            e.Handled = true;
            string termino = CampoBusqueda.Text.Trim();

            if (!_puedeCodigoBarras && !PareceEscaneo(termino))
            {
                TextoEstado.Text = "Este producto tiene código de barras: agrégalo con el lector o busca por nombre los que no tienen código.";
                return;
            }

            // Enter = lectura de código de barras: si coincide exacto, entra al carrito.
            var porCodigo = _catalogo.BuscarPorCodigo(termino, _filtro);
            if (porCodigo != null)
            {
                // Doble disparo del lector: el mismo código dentro de los 2 s no suma otra unidad.
                if (termino == _ultimoEscaneo && DateTime.Now < _bloqueoEscaneo)
                {
                    CampoBusqueda.Text = "";
                    return;
                }

                MarcarEscaneo(termino);
                Agregar(porCodigo, 1);
                return;
            }

            if (_resultados.Count == 1)
            {
                Agregar(_resultados[0].Modelo, Core.Utilidades.Numero.ADouble(_resultados[0].CantidadTexto));
            }
        }

        private void Agregar_Click(object sender, RoutedEventArgs e)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ProductoVista;
            if (vista != null)
            {
                Agregar(vista.Modelo, Core.Utilidades.Numero.ADouble(vista.CantidadTexto));
            }
        }

        /// <summary>Código escaneado con el foco fuera del buscador: se escribe y espera el Enter.</summary>
        /// <summary>Casi todos los caracteres llegaron seguidos: es un lector, no escritura.</summary>
        private bool PareceEscaneo(string termino)
        {
            return _caracteresRafaga >= Math.Max(6, (termino ?? "").Length - 1);
        }

        private void CodigoLeido(string codigo)
        {
            // El lector siempre puede agregar: el permiso solo limita la búsqueda escrita.
            // Los lectores baratos disparan dos veces: el segundo disparo se ignora.
            if (codigo == _ultimoEscaneo && DateTime.Now < _bloqueoEscaneo)
            {
                return;
            }
            MarcarEscaneo(codigo);

            CampoBusqueda.Text = codigo;
            CampoBusqueda.Focus();
            CampoBusqueda.CaretIndex = CampoBusqueda.Text.Length;
            TextoEstado.Text = "Escaneado: " + codigo + " · Enter o AGREGAR para sumarlo al carrito.";
        }

        /// <summary>Deja el reloj 2 s en la barra: durante ese tiempo se ignora el mismo código.</summary>
        private void MarcarEscaneo(string codigo)
        {
            _ultimoEscaneo = codigo;
            _bloqueoEscaneo = DateTime.Now.AddSeconds(2);
            MostrarReloj();
        }

        private void MostrarReloj()
        {
            RelojEscaneo.Visibility = Visibility.Visible;
            _relojEscaneo.Stop();
            _relojEscaneo.Start();
        }

        private void Cantidad_Menos(object sender, RoutedEventArgs e)
        {
            CambiarCantidad(sender, -1);
        }

        private void Cantidad_Mas(object sender, RoutedEventArgs e)
        {
            CambiarCantidad(sender, 1);
        }

        private void CambiarCantidad(object sender, int delta)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ProductoVista;
            if (vista == null)
            {
                return;
            }

            double actual = Core.Utilidades.Numero.ADouble(vista.CantidadTexto);
            double nueva = Math.Max(1, actual + delta);
            vista.CantidadTexto = nueva.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private void Agregar(Producto producto, double cantidad)
        {
            if (producto == null)
            {
                return;
            }
            if (cantidad <= 0)
            {
                TextoEstado.Text = "La cantidad debe ser mayor a cero.";
                return;
            }

            PreciosCalculados? preciosEspeciales = null;
            PreciosCalculados precioEspecial;
            if (_preciosEspeciales.TryGetValue(producto.Id, out precioEspecial))
            {
                preciosEspeciales = precioEspecial;
            }

            bool agregado = _alAgregar == null || _alAgregar(producto, cantidad, preciosEspeciales);

            // El precio especial es temporal: se descarta al agregar o al buscar de nuevo.
            _preciosEspeciales.Remove(producto.Id);

            if (_cerrarAlAgregar)
            {
                Close();
                return;
            }

            if (!agregado)
            {
                // No se agregó (sin stock, tasa vencida...): el motivo ya lo mostró el aviso.
                return;
            }

            TextoEstado.Text = "Agregado: " + producto.Nombre + " x" + cantidad;
            CampoBusqueda.Text = "";
            CampoBusqueda.Focus();
        }

        private void PrecioEspecial_Click(object sender, RoutedEventArgs e)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ProductoVista;
            if (vista == null || vista.Modelo == null ||
                _filtro != FiltroCatalogo.SoloMayor || !string.Equals(vista.Modelo.Mayor, "1", StringComparison.Ordinal))
            {
                return;
            }

            PreciosCalculados actual;
            if (!_preciosEspeciales.TryGetValue(vista.Id, out actual))
            {
                actual = _calculadora.Calcular(ProductoPrecioDe(vista.Modelo));
            }

            var ventana = new VentanaPrecioEspecial(vista.Modelo, _calculadora, actual)
            {
                Owner = this,
            };
            if (ventana.ShowDialog() == true)
            {
                _preciosEspeciales[vista.Id] = ventana.Precios;
                vista.AplicarPrecios(ventana.Precios);
                TextoEstado.Text = "Precio especial aplicado. Se quita al agregar o buscar de nuevo.";
            }
        }

        private static ProductoPrecio ProductoPrecioDe(Producto producto)
        {
            return new ProductoPrecio
            {
                CantidadUnidades = producto.CantidadUnidades,
                Origen = producto.Origen,
                PrecioCompra = producto.PrecioCompra,
                Porcentaje = producto.Porcentaje,
                Mayor = producto.Mayor,
                Tasas = producto.Tasas,
            };
        }

        private void Buscar(string termino)
        {
            if (_calculadora == null)
            {
                return;
            }

            string limpio = (termino ?? "").Trim();
            if (limpio.Length < 2)
            {
                _preciosEspeciales.Clear();
                _resultados.Clear();
                MensajeVacio.Visibility = Visibility.Visible;
                TextoResultados.Text = "";
                return;
            }

            var productos = _catalogo.Buscar(limpio, Maximo, _filtro);
            if (!_puedeCodigoBarras)
            {
                // Sin permiso: solo productos sin código de barras real.
                productos = productos
                    .Where(p => !Core.Utilidades.Barras.EsReal(p.CodigoBarras))
                    .ToList();
            }
            Mostrar(productos);
            TextoResultados.Text = productos.Count + " resultado(s)";
        }

        private void Mostrar(IEnumerable<Producto> productos)
        {
            // Al volver a buscar, cualquier precio especial vuelve al precio normal.
            _preciosEspeciales.Clear();
            _resultados.Clear();
            foreach (var producto in productos)
            {
                var vista = ProductoVista.Desde(producto, _calculadora);
                vista.MostrarBotonPrecio =
                    _filtro == FiltroCatalogo.SoloMayor && string.Equals(producto.Mayor, "1", StringComparison.Ordinal);
                _resultados.Add(vista);
            }

            MensajeVacio.Visibility = _resultados.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Miniaturas solo de las primeras filas; la caché evita repetir descargas.
            foreach (var vista in _resultados.Take(MaximoMiniaturas))
            {
                _ = vista.CargarImagenAsync(_imagenes);
            }
        }
    }
}
