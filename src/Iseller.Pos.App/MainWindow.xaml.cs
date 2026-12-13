using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Iseller.Pos.Core.Actualizacion;
using Iseller.Pos.Core.Api;
using Iseller.Pos.Core.Auth;
using Iseller.Pos.Core.Caja;
using Iseller.Pos.Core.Carrito;
using Iseller.Pos.Core.Configuracion;
using Iseller.Pos.Core.Datos;
using Iseller.Pos.Core.Imagenes;
using Iseller.Pos.Core.Impresion;
using Iseller.Pos.Core.Modelos;
using Iseller.Pos.Core.Precios;
using Newtonsoft.Json;

namespace Iseller.Pos.App
{
    public partial class MainWindow : Window
    {
        private static readonly CultureInfo Formato = CultureInfo.GetCultureInfo("es-VE");

        private readonly AppConfig _config;
        private readonly SesionLocal _sesion;
        private readonly AlmacenCredenciales _credenciales;
        private readonly CatalogoRepositorio _catalogo = new CatalogoRepositorio();
        private readonly CarritoRepositorio _carritoRepo = new CarritoRepositorio();
        private readonly VentasRepositorio _ventasRepo = new VentasRepositorio();
        private readonly CajaRepositorio _cajaRepo = new CajaRepositorio();
        private readonly ReservadosRepositorio _reservadosRepo = new ReservadosRepositorio();
        private readonly ImagenCache _imagenes;
        private readonly Carrito _carrito = new Carrito();
        private readonly ObservableCollection<ItemCarritoVista> _lineas = new ObservableCollection<ItemCarritoVista>();
        private readonly ObservableCollection<VentaVista> _pendientes = new ObservableCollection<VentaVista>();
        private readonly List<VentaVista> _pendientesTodas = new List<VentaVista>();
        private readonly ObservableCollection<ReservadoVista> _reservados = new ObservableCollection<ReservadoVista>();
        private readonly ObservableCollection<VentaVista> _enviados = new ObservableCollection<VentaVista>();

        private CalculadoraPrecios _calculadora;
        private Tasas _tasas;
        private bool _sincronizando;
        private bool _enviando;
        private bool _preguntandoCaja;
        private bool? _estadoEnLinea;
        private int? _filtroCajero;
        private EstadoCaja _estadoCaja;

        // Antiduplicado del lector: el mismo código escaneado dos veces seguidas.
        private string _ultimoCodigo;
        private DateTime _bloqueoEscaneo = DateTime.MinValue;

        // Cada 30 s se comprueba internet: si acaba de llegar, se envían pendientes y se
        // sincroniza (y se busca actualización). Sin internet no molesta al cajero.
        private readonly DispatcherTimer _relojConexion = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30),
        };

        public MainWindow(AppConfig config, SesionLocal sesion, AlmacenCredenciales credenciales)
        {
            InitializeComponent();

            _config = config;
            _sesion = sesion;
            _credenciales = credenciales;

            TextoSucursal.Text = "Sucursal: " + sesion.SucursalNombre;
            TablaCarrito.ItemsSource = _lineas;
            TablaPendientes.ItemsSource = _pendientes;
            TablaReservados.ItemsSource = _reservados;
            TablaEnviados.ItemsSource = _enviados;
            _imagenes = new ImagenCache(config.BaseImagenes);
            new LectorBarras(this, CodigoLeido);

            BotonCredito.Visibility = TienePermiso(11) ? Visibility.Visible : Visibility.Collapsed;
            BotonDescuento.Visibility = TienePermiso(12) ? Visibility.Visible : Visibility.Collapsed;
            // Siempre se entra al detal: si quedara en "al mayor", el buscador solo
            // mostraría esos productos y parecería que no hay resultados.
            _sesion.ModoMayor = false;
            AplicarModoMayor();

            // El administrador ve y sincroniza lo de todos los cajeros; cada cajero solo lo suyo.
            AccionesPendientes.Visibility = _sesion.Nivel == 1 ? Visibility.Visible : Visibility.Collapsed;
            AccionesEnviados.Visibility = _sesion.Nivel == 1 ? Visibility.Visible : Visibility.Collapsed;

            _relojConexion.Tick += (s, e) => { _ = RevisarConexionAsync(); };

            VentanaMaximizada.Aplicar(this);

            Loaded += MainWindow_Loaded;
        }

        private bool TienePermiso(int idMenu)
        {
            return _sesion.Nivel == 1 || _sesion.Permisos.Contains(idMenu);
        }

        /// <summary>
        /// Productos "al mayor": el servidor ya los filtra al descargar, pero el catálogo local
        /// es del equipo (lo puede haber bajado un administrador), así que se filtra otra vez.
        /// </summary>
        private bool PuedeMayor
        {
            get { return _sesion.Nivel == 1 || _sesion.PuedeVenderAlMayor; }
        }

        /// <summary>
        /// Con el suiche en "al detal" se ven todos los productos (los al mayor incluidos);
        /// en "al mayor" solo esos. Sin permiso, siempre solo detal.
        /// </summary>
        private FiltroCatalogo FiltroBusqueda
        {
            get
            {
                if (!PuedeMayor)
                {
                    return FiltroCatalogo.SoloDetal;
                }
                return _sesion.ModoMayor ? FiltroCatalogo.SoloMayor : FiltroCatalogo.Todos;
            }
        }

        private void AplicarModoMayor()
        {
            bool mayor = PuedeMayor && _sesion.ModoMayor;
            SuicheMayor.Visibility = PuedeMayor ? Visibility.Visible : Visibility.Collapsed;
            SuicheMayor.IsChecked = mayor;
            SuicheMayor.Content = mayor ? "VENTA AL MAYOR" : "VENTA AL DETAL";
            SuicheMayor.ToolTip = mayor
                ? "El buscador muestra solo productos al mayor"
                : "El buscador muestra solo productos al detal";
        }

        private void SuicheMayor_Click(object sender, RoutedEventArgs e)
        {
            _sesion.ModoMayor = SuicheMayor.IsChecked == true;
            _credenciales.Guardar(_sesion);
            AplicarModoMayor();
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            CargarDesdeDisco();
            CargarCarrito();
            RefrescarPendientes();
            RefrescarReservados();
            RefrescarEnviados();
            AplicarEstadoCaja(true);

            await EnviarPendientesAsync();
            await SincronizarAsync(true);
            _relojConexion.Start();
            // Arranque con internet: se busca actualización (silenciosa).
            await BuscarActualizacionAsync(true);
        }

        /// <summary>
        /// Comprueba internet cada 30 s. Si acaba de llegar, envía lo pendiente, sincroniza el
        /// catálogo y busca actualización; si ya había internet y quedan pendientes, reintenta.
        /// </summary>
        private async Task RevisarConexionAsync()
        {
            if (_sincronizando || _enviando)
            {
                return;
            }

            bool enLinea;
            try
            {
                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    enLinea = (await api.HeartbeatAsync(_sesion.Token)).HasValue;
                }
            }
            catch (Exception)
            {
                enLinea = false;
            }

            bool llegoInternet = enLinea && _estadoEnLinea == false;
            bool cambio = _estadoEnLinea != enLinea;
            _estadoEnLinea = enLinea;

            if (cambio)
            {
                Conexion(enLinea, enLinea ? "En línea" : "Sin conexión");
            }

            if (llegoInternet)
            {
                Aviso("Internet detectado: enviando pendientes y sincronizando…");
                await EnviarPendientesAsync();
                await SincronizarAsync();
                await BuscarActualizacionAsync(true);
                return;
            }

            if (enLinea && (_ventasRepo.ContarPendientes() + _cajaRepo.ContarPendientes()) > 0)
            {
                await EnviarPendientesAsync();
            }

            if (enLinea)
            {
                // Refresco barato: ve lo que vendieron las otras cajas.
                await RefrescarStockAsync();
            }
        }

        /// <summary>Pide el stock de la sucursal y lo aplica sobre las ventas locales sin enviar.</summary>
        private async Task RefrescarStockAsync()
        {
            try
            {
                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    var stock = await api.DescargarStockAsync(_sesion.Token);
                    if (stock.Ok && stock.Stock != null && stock.Stock.Count > 0)
                    {
                        _catalogo.ActualizarStock(stock.Stock, stock.Version);
                    }
                }
            }
            catch (Exception)
            {
                // Sin conexión: se reintenta en el siguiente ciclo.
            }
        }

        // ── Catálogo ───────────────────────────────────────────────────────────────

        private void CargarDesdeDisco()
        {
            _tasas = _catalogo.ObtenerTasas();
            _calculadora = CrearCalculadora(_tasas);
            ActualizarTasas(_tasas);

            int total = _catalogo.ContarProductos();
            if (total == 0)
            {
                TextoCatalogo.Text = "Sin catálogo descargado";
                return;
            }

            TextoCatalogo.Text = _ventasRepo.ContarPendientes() + " por enviar · " + total + " productos";
        }

        private CalculadoraPrecios CrearCalculadora(Tasas tasas)
        {
            if (tasas == null)
            {
                return null;
            }
            return new CalculadoraPrecios(new ParametrosPrecios
            {
                PesoDolar = tasas.PesoDolar,
                PesoBolivar = tasas.PesoBolivar,
                DolarBolivar = tasas.DolarBolivar,
                BolivarPeso = tasas.BolivarPeso,
                Bcv = tasas.Bcv,
                PrecioDolarVisible = tasas.PrecioDolarVisible,
                PrecioPesoVisible = tasas.PrecioPesoVisible,
            });
        }

        private void ActualizarTasas(Tasas tasas)
        {
            if (tasas == null)
            {
                AvisoTasas.Visibility = Visibility.Visible;
                TextoAvisoTasas.Text = "No hay tasas de cambio descargadas. Conecta para obtenerlas.";
                TextoTasas.Visibility = Visibility.Collapsed;
                return;
            }

            TimeSpan? antiguedad = ReglaSesion.AntiguedadTasa(tasas, DateTimeOffset.Now);
            string texto = antiguedad.HasValue ? AntiguedadLegible(antiguedad.Value) : "desconocida";

            if (ReglaSesion.TasaVencida(tasas, DateTimeOffset.Now))
            {
                AvisoTasas.Visibility = Visibility.Visible;
                TextoAvisoTasas.Text = "La tasa tiene " + texto +
                    " sin actualizar. Límite para vender: 48 h. Conecta para seguir vendiendo.";
            }
            else
            {
                AvisoTasas.Visibility = Visibility.Collapsed;
            }

            TextoEstado.Text = _sesion.Nombre + " · " + (_sesion.Nivel == 1 ? "administrador" : "cajero") +
                               " · tasa " + texto;

            // Tasas vigentes a la vista, con el mismo formato que los precios.
            TextoTasas.Text = "1$ = " + tasas.DolarBolivar.ToString("N2", Formato) + " Bs · 1$ = " +
                              tasas.PesoDolar.ToString("N0", Formato) + " Cop";
            TextoTasas.ToolTip = "BCV: " + tasas.Bcv.ToString("N2", Formato) + " Bs por dólar\n" +
                                 "Dólar: " + tasas.DolarBolivar.ToString("N2", Formato) + " Bs por dólar\n" +
                                 "Peso: " + tasas.PesoDolar.ToString("N0", Formato) + " Cop por dólar\n" +
                                 "1 Bs = " + tasas.BolivarPeso.ToString("N4", Formato) + " Cop";
            TextoTasas.Visibility = Visibility.Visible;
        }

        // ── Carrito ────────────────────────────────────────────────────────────────

        private void CargarCarrito()
        {
            _carrito.Cargar(_carritoRepo.Cargar());
            RefrescarCarrito();
        }

        private void PersistirCarrito()
        {
            _carritoRepo.Reemplazar(_carrito.Items);
        }

        private void RefrescarCarrito()
        {
            _lineas.Clear();
            foreach (var item in _carrito.Items.OrderBy(i => i.Name))
            {
                _lineas.Add(new ItemCarritoVista { Item = item });
            }

            if (_carrito.Vacio)
            {
                TextoTotales.Text = "Carrito vacío";
                TextoTotales.Visibility = Visibility.Visible;
                PanelTotales.Visibility = Visibility.Collapsed;
                TablaCarrito.Visibility = Visibility.Collapsed;
                CarritoVacio.Visibility = Visibility.Visible;
            }
            else
            {
                // Cada moneda con su color, igual que el POS web.
                TotalCop.Text = _carrito.TotalPeso.ToString("N0", Formato) + " Cop";
                TotalBs.Text = _carrito.TotalBs.ToString("N2", Formato) + " Bs";
                TotalUsd.Text = "$" + _carrito.TotalUsd.ToString("N2", Formato);
                TextoTotales.Visibility = Visibility.Collapsed;
                PanelTotales.Visibility = Visibility.Visible;
                TablaCarrito.Visibility = Visibility.Visible;
                CarritoVacio.Visibility = Visibility.Collapsed;
            }

            TextoCatalogo.Text = _ventasRepo.ContarPendientes() + " por enviar";
        }

        private bool PuedeVender()
        {
            if (_carrito.Vacio)
            {
                Aviso("El carrito está vacío.");
                return false;
            }
            if (CajaExigida && CajaReglas.BloqueaVenta(_estadoCaja))
            {
                Aviso(_estadoCaja == EstadoCaja.Cerrada
                    ? "La caja está cerrada. Reábrela para vender."
                    : "Abre la caja antes de vender.");
                return false;
            }
            if (_calculadora == null || ReglaSesion.TasaVencida(_tasas, DateTimeOffset.Now))
            {
                Aviso("No se puede vender: la tasa está vencida o no hay tasas. Conecta y sincroniza.");
                return false;
            }
            return true;
        }

        private void Agregar(Producto producto, double cantidad)
        {
            Agregar(producto, cantidad, null);
        }

        private bool Agregar(Producto producto, double cantidad, PreciosCalculados? preciosEspeciales)
        {
            if (producto == null || _calculadora == null)
            {
                Aviso("Sincroniza el catálogo antes de vender.");
                return false;
            }
            if (cantidad <= 0)
            {
                Aviso("La cantidad debe ser mayor a cero.");
                return false;
            }
            if (!PuedeAgregar(producto, cantidad))
            {
                return false;
            }

            _carrito.Agregar(producto, _calculadora, cantidad, preciosEspeciales);
            PersistirCarrito();
            RefrescarCarrito();
            return true;
        }

        /// <summary>Unidades que se pueden vender (pacas si es al mayor).</summary>
        private static double DisponibleVenta(Producto producto)
        {
            double stock = producto.Stock;
            if (producto.Mayor == "1")
            {
                double paca = Math.Max(1, producto.CantidadUnidades);
                return Math.Floor(stock / paca + 0.0000001);
            }
            return stock;
        }

        /// <summary>
        /// Con "Bloquear ventas sin stock" activo, corta antes de sumar: mismo criterio
        /// que disponibilidadVenta() del POS web.
        /// </summary>
        private bool PuedeAgregar(Producto producto, double cantidad)
        {
            if (_sesion.Configuracion == null || _sesion.Configuracion.LimitarVentaSinStock != 1)
            {
                return true;
            }

            double disponible = DisponibleVenta(producto);
            if (disponible <= 0)
            {
                Aviso("Este producto no tiene stock disponible para vender.");
                Toast.Mostrar("Este producto no tiene stock disponible para vender.", true);
                return false;
            }

            double enCarrito = _carrito.Items.Where(i => i.Id == producto.Id).Sum(i => i.Qty);
            if (enCarrito + cantidad > disponible + 0.0001)
            {
                string mensaje = "No hay stock suficiente. Disponible: " + disponible.ToString("0.###", Formato) + ".";
                Aviso(mensaje);
                Toast.Mostrar(mensaje, true);
                return false;
            }
            return true;
        }

        /// <summary>Busca el producto del carrito para validar el stock al sumar.</summary>
        private Producto ProductoDelCarrito(int id)
        {
            return _catalogo.Productos(true).FirstOrDefault(p => p.Id == id);
        }

        /// <summary>Búsqueda modal, igual que el POS web: se ve el nombre completo y se agrega.</summary>
        private void Buscar_Click(object sender, RoutedEventArgs e)
        {
            AbrirBusqueda(null);
        }

        /// <summary>
        /// Abre el buscador. Con <paramref name="codigo"/> (lectura del escáner) deja el producto
        /// a la vista y espera el Enter del cajero: los lectores baratos a veces disparan dos veces.
        /// </summary>
        private void AbrirBusqueda(string codigo)
        {
            if (_calculadora == null)
            {
                Aviso("Sincroniza el catálogo antes de vender.");
                return;
            }

            var ventana = new VentanaBusqueda(_catalogo, _imagenes, _calculadora, Agregar, FiltroBusqueda, codigo,
                                              _sesion.PuedeBuscarCodigoBarras)
            {
                Owner = this,
            };
            ventana.ShowDialog();
        }

        private void Sumar_Click(object sender, RoutedEventArgs e)
        {
            Ajustar(sender, 1);
        }

        private void Restar_Click(object sender, RoutedEventArgs e)
        {
            Ajustar(sender, -1);
        }

        private void Ajustar(object sender, double delta)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ItemCarritoVista;
            if (vista == null)
            {
                return;
            }

            if (delta > 0)
            {
                var producto = ProductoDelCarrito(vista.Item.Id);
                if (producto != null && !PuedeAgregar(producto, delta))
                {
                    return;
                }
            }

            _carrito.Ajustar(vista.Item.Id, delta);
            PersistirCarrito();
            RefrescarCarrito();
        }

        private void Quitar_Click(object sender, RoutedEventArgs e)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ItemCarritoVista;
            if (vista == null)
            {
                return;
            }
            _carrito.Quitar(vista.Item.Id);
            PersistirCarrito();
            RefrescarCarrito();
        }

        private void Destruir_Click(object sender, RoutedEventArgs e)
        {
            if (_carrito.Vacio)
            {
                return;
            }
            if (MessageBox.Show(this, "¿Vaciar el carrito?", "Confirmar",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _carrito.Vaciar();
            _carritoRepo.Vaciar();
            RefrescarCarrito();
        }

        // ── Carritos reservados ────────────────────────────────────────────────────

        private void Reservar_Click(object sender, RoutedEventArgs e)
        {
            if (_carrito.Vacio)
            {
                Aviso("El carrito está vacío.");
                return;
            }

            var ventana = new VentanaReserva { Owner = this };
            if (ventana.ShowDialog() != true)
            {
                return;
            }

            _reservadosRepo.Guardar(new Reservado
            {
                Id = Guid.NewGuid().ToString(),
                Cliente = ventana.Cliente,
                CreadaEn = DateTimeOffset.Now,
                ProductosJson = JsonConvert.SerializeObject(_carrito.Items),
            });

            _carrito.Vaciar();
            _carritoRepo.Vaciar();
            RefrescarCarrito();
            RefrescarReservados();
            Aviso("Carrito reservado.");
        }

        private void RefrescarReservados()
        {
            _reservados.Clear();
            var lista = _reservadosRepo.Listar();
            foreach (var reservado in lista)
            {
                _reservados.Add(new ReservadoVista { Reservado = reservado });
            }
            HeaderReservados.Text = lista.Count > 0
                ? "Reservados (" + lista.Count + ")"
                : "Reservados";
        }

        private void Retomar_Click(object sender, RoutedEventArgs e)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ReservadoVista;
            if (vista == null)
            {
                return;
            }

            var reservado = _reservadosRepo.Obtener(vista.Reservado.Id);
            if (reservado == null)
            {
                RefrescarReservados();
                return;
            }

            _carrito.Cargar(reservado.Productos());
            _carritoRepo.Reemplazar(_carrito.Items);
            _reservadosRepo.Eliminar(reservado.Id);
            RefrescarCarrito();
            RefrescarReservados();
            TabControlPrincipal.SelectedIndex = 0;
            Aviso("Carrito retomado.");
        }

        private void EliminarReservado_Click(object sender, RoutedEventArgs e)
        {
            var vista = (sender as FrameworkElement)?.DataContext as ReservadoVista;
            if (vista == null)
            {
                return;
            }

            if (MessageBox.Show(this, "¿Eliminar el carrito reservado?", "Confirmar",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _reservadosRepo.Eliminar(vista.Reservado.Id);
            RefrescarReservados();
        }

        private void RefrescarEnviados()
        {
            _enviados.Clear();
            // El administrador ve lo enviado por todos los cajeros (para supervisar); cada cajero
            // solo ve lo suyo, porque el POS puede haber sido usado por varios el mismo día.
            var lista = _ventasRepo.Enviadas(DateTimeOffset.Now.AddDays(-7), DateTimeOffset.Now.AddDays(1),
                                             _sesion.Nivel == 1 ? (int?)null : _sesion.UsuarioId);
            foreach (var venta in lista)
            {
                _enviados.Add(new VentaVista { Venta = venta });
            }
            HeaderEnviados.Text = lista.Count > 0
                ? "Enviados (" + lista.Count + ")"
                : "Enviados";
        }

        // ── Venta ──────────────────────────────────────────────────────────────────

        private void Vender_Click(object sender, RoutedEventArgs e)
        {
            Vender();
        }

        private void Vender()
        {
            if (!PuedeVender())
            {
                return;
            }

            var dialogo = new VentanaPago(false, _sesion.Configuracion.RegistroClientes, _carrito, BuscarCliente)
            {
                Owner = this,
            };
            if (dialogo.ShowDialog() == true)
            {
                ProcesarVenta(dialogo.MetodoPago, Despacho.Venta, dialogo.Cliente, dialogo.PagosFraccionados);
            }
        }

        private void Credito_Click(object sender, RoutedEventArgs e)
        {
            if (!PuedeVender())
            {
                return;
            }

            var dialogo = new VentanaPago(true, 1, _carrito, BuscarCliente) { Owner = this };
            if (dialogo.ShowDialog() == true)
            {
                ProcesarVenta("0", Despacho.Credito, dialogo.Cliente);
            }
        }

        private void Descuento_Click(object sender, RoutedEventArgs e)
        {
            if (!PuedeVender())
            {
                return;
            }
            if (MessageBox.Show(this, "Se descontarán productos del almacén. ¿Continuar?", "Confirmar",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }
            ProcesarVenta("0", Despacho.Descuento, new Cliente());
        }

        private void ProcesarVenta(string metodoPago, int despacho, Cliente cliente,
                                   System.Collections.Generic.Dictionary<string, double> pagos = null)
        {
            Venta venta;
            try
            {
                venta = VentaFabrica.Crear(_carrito, metodoPago, despacho, cliente, _sesion, _tasas, DateTimeOffset.Now, pagos);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "No se pudo armar la venta", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var validacion = ValidadorVenta.Validar(venta);
            if (!validacion.Valido)
            {
                MessageBox.Show(this, validacion.Error, "Venta inválida", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            try
            {
                _ventasRepo.Guardar(venta);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "No se pudo guardar la venta: " + ex.Message, "Error",
                                MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // El stock local baja al instante; el refresco lo reconcilia con el servidor.
            try
            {
                _catalogo.AplicarVenta(venta, 1);
            }
            catch (Exception)
            {
                // Si falla, el próximo refresco de stock lo corrige.
            }

            _carrito.Vaciar();
            _carritoRepo.Vaciar();
            RefrescarCarrito();
            RefrescarPendientes();
            _ = EnviarPendientesAsync();

            if (_sesion.Configuracion.Tickets == 1)
            {
                Imprimir(venta);
            }
            else
            {
                Aviso("Venta guardada. Queda como pendiente de enviar.");
            }
        }

        private void Imprimir(Venta venta)
        {
            var opciones = _config.ComoOpcionesImpresion();
            string impresora = opciones.Impresora;
            if (string.IsNullOrWhiteSpace(impresora))
            {
                impresora = ImpresoraRaw.Predeterminada();
            }

            if (string.IsNullOrWhiteSpace(impresora))
            {
                Aviso("Venta guardada, pero no hay impresora configurada (Ajustes).");
                return;
            }

            try
            {
                opciones.Impresora = impresora;
                byte[] datos = TicketEscPos.Generar(venta, _sesion.SucursalNombre, opciones);
                ImpresoraRaw.Enviar(impresora, datos);
                Aviso("Venta guardada e impresa en \"" + impresora + "\".");
            }
            catch (Exception ex)
            {
                Aviso("Venta guardada, pero no se imprimió: " + ex.Message);
            }
        }

        private void Cambio_Click(object sender, RoutedEventArgs e)
        {
            if (_carrito.Vacio)
            {
                Aviso("El carrito está vacío.");
                return;
            }

            var ventana = new VentanaCambio(_carrito.TotalPeso, _carrito.TotalUsd, _carrito.TotalBs)
            {
                Owner = this,
            };
            ventana.ShowDialog();
        }

        private Cliente BuscarCliente(string cedula)
        {
            return _catalogo.ObtenerCliente(cedula);
        }

        // ── Caja ───────────────────────────────────────────────────────────────────

        private bool CajaExigida
        {
            get { return CajaReglas.Requiere(_sesion.Configuracion, _sesion.Nivel); }
        }

        private void AplicarEstadoCaja(bool preguntarApertura)
        {
            _estadoCaja = _cajaRepo.Estado(_sesion.UsuarioId, DateTime.Today);

            if (!CajaExigida)
            {
                AvisoCaja.Visibility = Visibility.Collapsed;
                BotonCerrarCaja.Visibility = Visibility.Collapsed;
                return;
            }

            BotonCerrarCaja.Visibility = _estadoCaja == EstadoCaja.Abierta
                ? Visibility.Visible
                : Visibility.Collapsed;
            BotonAbrirCaja.Visibility = _estadoCaja == EstadoCaja.SinApertura
                ? Visibility.Visible
                : Visibility.Collapsed;
            BotonReabrirCaja.Visibility = _estadoCaja == EstadoCaja.Cerrada
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (_estadoCaja == EstadoCaja.Abierta)
            {
                AvisoCaja.Visibility = Visibility.Collapsed;
                return;
            }

            AvisoCaja.Visibility = Visibility.Visible;
            TextoAvisoCaja.Text = _estadoCaja == EstadoCaja.Cerrada
                ? "Caja cerrada. Reabre la caja para volver a vender."
                : "La caja no está abierta. Registra la apertura para vender.";

            if (preguntarApertura && _estadoCaja == EstadoCaja.SinApertura)
            {
                AbrirCajaDialogo();
            }
        }

        private void AbrirCaja_Click(object sender, RoutedEventArgs e)
        {
            AbrirCajaDialogo();
        }

        private void AbrirCajaDialogo()
        {
            if (_preguntandoCaja)
            {
                return;
            }
            _preguntandoCaja = true;
            try
            {
                var ventana = new VentanaCaja(false) { Owner = this };
                if (ventana.ShowDialog() != true)
                {
                    return;
                }

                _cajaRepo.Guardar(new RegistroCaja
                {
                    Id = Guid.NewGuid().ToString(),
                    Tipo = "apertura",
                    CreadaEn = DateTimeOffset.Now,
                    Observaciones = ventana.Observaciones,
                    UsuarioId = _sesion.UsuarioId,
                    Montos = ventana.Montos,
                });

                AplicarEstadoCaja(false);
                Aviso("Caja abierta. El movimiento se enviará al sincronizar.");
                _ = EnviarPendientesAsync();
            }
            finally
            {
                _preguntandoCaja = false;
            }
        }

        private void CerrarCaja_Click(object sender, RoutedEventArgs e)
        {
            if (_estadoCaja != EstadoCaja.Abierta)
            {
                return;
            }

            var ventana = new VentanaCaja(true) { Owner = this };
            if (ventana.ShowDialog() != true)
            {
                return;
            }

            _cajaRepo.Guardar(new RegistroCaja
            {
                Id = Guid.NewGuid().ToString(),
                Tipo = "cierre",
                CreadaEn = DateTimeOffset.Now,
                Observaciones = ventana.Observaciones,
                UsuarioId = _sesion.UsuarioId,
                Montos = ventana.Montos,
            });

            AplicarEstadoCaja(false);
            Aviso("Caja cerrada. No se puede vender hasta reabrirla.");
            _ = EnviarPendientesAsync();
        }

        private async void ReabrirCaja_Click(object sender, RoutedEventArgs e)
        {
            var ultimo = _cajaRepo.UltimoDelDia(_sesion.UsuarioId, DateTime.Today);
            if (ultimo == null || !ultimo.EsCierre)
            {
                AplicarEstadoCaja(false);
                return;
            }

            try
            {
                // Primero sube lo pendiente (ventas y el propio cierre), luego reabre.
                await EnviarPendientesAsync();

                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    var resultado = await api.ReabrirCajaAsync(_sesion.Token, ultimo.Id);
                    if (!resultado.Ok)
                    {
                        MessageBox.Show(this, resultado.Error ?? "No se pudo reabrir la caja.",
                            "Reabrir caja", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }

                _cajaRepo.Eliminar(ultimo.Id);
                AplicarEstadoCaja(false);
                Aviso("Caja reabierta.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Para reabrir la caja necesitas conexión: " + ex.Message,
                    "Reabrir caja", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RefrescarPendientes()
        {
            bool admin = _sesion.Nivel == 1;
            _pendientesTodas.Clear();
            foreach (var venta in _ventasRepo.Pendientes())
            {
                // Cada cajero solo ve lo suyo; el administrador ve la cola completa del equipo
                // y puede enviarla (cada venta conserva el usuario que la hizo).
                if (admin || venta.UsuarioId == _sesion.UsuarioId)
                {
                    _pendientesTodas.Add(new VentaVista { Venta = venta });
                }
            }

            var opciones = new List<CajeroOpcion>
            {
                new CajeroOpcion { Id = null, Nombre = "Todos los cajeros (" + _pendientesTodas.Count + ")" },
            };
            foreach (var grupo in _pendientesTodas
                         .GroupBy(v => new { v.Venta.UsuarioId, v.Venta.UsuarioNombre })
                         .OrderBy(g => g.Key.UsuarioNombre))
            {
                opciones.Add(new CajeroOpcion
                {
                    Id = grupo.Key.UsuarioId,
                    Nombre = grupo.Key.UsuarioNombre + " (" + grupo.Count() + ")",
                });
            }

            FiltroCajero.ItemsSource = opciones;
            FiltroCajero.SelectedIndex = 0; // dispara el filtro y llena la tabla

            HeaderPendientes.Text = _pendientesTodas.Count > 0
                ? "No guardados (" + _pendientesTodas.Count + ")"
                : "No guardados";

            TextoCatalogo.Text = (_ventasRepo.ContarPendientes() + _cajaRepo.ContarPendientes()) + " por enviar";
        }

        private void FiltroCajero_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var opcion = FiltroCajero.SelectedItem as CajeroOpcion;
            _filtroCajero = opcion != null ? opcion.Id : (int?)null;
            AplicarFiltroPendientes();
        }

        /// <summary>Al abrir "No guardados" se relee la cola, por si otro cajero dejó ventas.</summary>
        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // El SelectionChanged de los combos de dentro burbujea hasta aquí: se filtra.
            if (!ReferenceEquals(e.OriginalSource, TabControlPrincipal))
            {
                return;
            }
            if (ReferenceEquals(TabControlPrincipal.SelectedItem, TabPendientes))
            {
                RefrescarPendientes();
            }
        }

        private void AplicarFiltroPendientes()
        {
            _pendientes.Clear();
            foreach (var vista in _pendientesTodas)
            {
                if (_filtroCajero == null || vista.Venta.UsuarioId == _filtroCajero)
                {
                    _pendientes.Add(vista);
                }
            }
        }

        private async void EnviarTodos_Click(object sender, RoutedEventArgs e)
        {
            await EnviarPendientesAsync(null);
        }

        private async void EnviarFiltrados_Click(object sender, RoutedEventArgs e)
        {
            await EnviarPendientesAsync(_filtroCajero);
        }

        // ── Atajos y lector de barras ──────────────────────────────────────────────

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled)
            {
                return;
            }

            bool enCampo = Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is PasswordBox;
            if (enCampo || e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl || e.Key == Key.LeftAlt ||
                e.Key == Key.RightAlt)
            {
                return;
            }

            switch (e.Key)
            {
                case Key.B:
                    e.Handled = true;
                    Buscar_Click(sender, null);
                    return;
                case Key.V:
                    e.Handled = true;
                    Vender();
                    return;
                case Key.C:
                    e.Handled = true;
                    Cambio_Click(sender, null);
                    return;
                case Key.Add:
                case Key.OemPlus:
                    e.Handled = true;
                    AjustarSeleccionado(1);
                    return;
                case Key.Subtract:
                case Key.OemMinus:
                    e.Handled = true;
                    AjustarSeleccionado(-1);
                    return;
            }

            // Los dígitos y el Enter los consume LectorBarras (lector de código de barras).
        }

        private void AjustarSeleccionado(double delta)
        {
            var vista = TablaCarrito.SelectedItem as ItemCarritoVista;
            if (vista == null)
            {
                return;
            }

            if (delta > 0)
            {
                var producto = ProductoDelCarrito(vista.Item.Id);
                if (producto != null && !PuedeAgregar(producto, delta))
                {
                    return;
                }
            }

            _carrito.Ajustar(vista.Item.Id, delta);
            PersistirCarrito();
            RefrescarCarrito();
        }

        /// <summary>Código de barras leído: muestra el producto y espera el Enter del cajero.</summary>
        private void CodigoLeido(string codigo)
        {
            // Doble disparo del lector: el mismo código dentro de 2 s se ignora.
            if (codigo == _ultimoCodigo && DateTime.Now < _bloqueoEscaneo)
            {
                return;
            }
            _ultimoCodigo = codigo;
            _bloqueoEscaneo = DateTime.Now.AddSeconds(2);

            // Escanear siempre se permite: el permiso solo limita la búsqueda escrita.
            var producto = _catalogo.BuscarPorCodigo(codigo, FiltroBusqueda);
            if (producto == null)
            {
                Aviso("El producto con código " + codigo + " no está en el catálogo.");
                return;
            }
            if (_calculadora == null)
            {
                Aviso("Sincroniza el catálogo antes de vender.");
                return;
            }

            // El escaneo usa su propio modal (no el buscador): cantidad y cuenta de 4 s.
            var ventana = new VentanaEscaner(producto, _imagenes, _calculadora, _config.SegundosEscaner, Agregar)
            {
                Owner = this,
            };
            ventana.ShowDialog();
        }

        // ── Eventos de UI ──────────────────────────────────────────────────────────

        /// <summary>Pantalla de consulta de precios: el cliente escanea y ve el precio.</summary>
        private void ConsultaPrecios_Click(object sender, RoutedEventArgs e)
        {
            if (_calculadora == null)
            {
                Aviso("Sincroniza el catálogo antes de consultar precios.");
                return;
            }

            var ventana = new VentanaConsultaPrecios(_catalogo, _imagenes, _calculadora, PuedeMayor)
            {
                Owner = this,
            };
            ventana.ShowDialog();
        }

        /// <summary>Últimas ventas del cajero, con la opción de deshacerlas.</summary>
        private void UltimasVentas_Click(object sender, RoutedEventArgs e)
        {
            var ventas = _ventasRepo.Ultimas(_sesion.UsuarioId, 5);
            var ventana = new VentanaUltimasVentas(ventas, DeshacerVentaAsync) { Owner = this };
            ventana.ShowDialog();
        }

        /// <summary>
        /// Deshace una venta: si sigue pendiente se quita de la cola; si ya se envió, se anula en
        /// el servidor (que devuelve el stock) y después se quita de la caja. Devuelve null si
        /// salió bien, o el motivo del fallo.
        /// </summary>
        private async Task<string> DeshacerVentaAsync(Venta venta)
        {
            if (venta == null)
            {
                return "Venta inválida.";
            }

            if (venta.Estado == EstadoVenta.Enviada)
            {
                var sesionCajero = _credenciales.BuscarPorId(venta.UsuarioId);
                if (sesionCajero == null)
                {
                    return "El cajero " + venta.UsuarioNombre + " no tiene sesión guardada en este " +
                           "equipo; debe entrar una vez con internet para poder anular su venta.";
                }

                try
                {
                    using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                    {
                        var resultado = await api.AnularVentaAsync(sesionCajero.Token, venta.IdPedido);
                        if (!resultado.Ok)
                        {
                            return resultado.Error ?? "No se pudo anular la venta en el servidor.";
                        }
                    }
                }
                catch (Exception ex)
                {
                    return "Para anular una venta ya enviada necesitas conexión: " + ex.Message;
                }
            }

            try
            {
                _ventasRepo.Eliminar(venta.IdPedido);
                // Se devuelve al stock local lo que la venta había descontado.
                _catalogo.AplicarVenta(venta, -1);
            }
            catch (Exception ex)
            {
                return "No se pudo quitar la venta de la caja: " + ex.Message;
            }

            RefrescarPendientes();
            RefrescarEnviados();
            TextoCatalogo.Text = (_ventasRepo.ContarPendientes() + _cajaRepo.ContarPendientes()) + " por enviar";
            Aviso("Venta deshecha.");

            if (venta.Estado == EstadoVenta.Enviada)
            {
                // El servidor devolvió el stock: se refresca el catálogo local.
                await SincronizarAsync();
            }
            return null;
        }

        private void Ajustes_Click(object sender, RoutedEventArgs e)
        {
            Ajustes();
        }

        private async void Ajustes()
        {
            var ajustes = new VentanaAjustes(_config) { Owner = this };
            if (ajustes.ShowDialog() != true)
            {
                return;
            }

            if (ajustes.PedirActualizacion)
            {
                await BuscarActualizacionAsync(false);
                return;
            }
            Aviso("Ajustes guardados.");
        }

        /// <summary>Abre el menú de sincronización del topbar (hamburguesa).</summary>
        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            var boton = sender as Button;
            if (boton == null || boton.ContextMenu == null)
            {
                return;
            }

            boton.ContextMenu.PlacementTarget = boton;
            boton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            boton.ContextMenu.IsOpen = true;
        }

        // ── Sincronización y auxiliares ────────────────────────────────────────────

        private async void Enviar_Click(object sender, RoutedEventArgs e)
        {
            // El cajero solo sube lo suyo; el administrador sube la cola completa.
            await EnviarPendientesAsync(_sesion.Nivel == 1 ? (int?)null : _sesion.UsuarioId);
        }

        private async void Sincronizar_Click(object sender, RoutedEventArgs e)
        {
            await SincronizarAsync();
        }

        private async void Verificar_Click(object sender, RoutedEventArgs e)
        {
            PuntoConexion.Fill = (Brush)FindResource("WarningBrush");
            TextoEstadoConexion.Text = "Comprobando…";
            try
            {
                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    var hora = await api.HeartbeatAsync(_sesion.Token);
                    Conexion(hora.HasValue, hora.HasValue ? "En línea" : "Sin conexión (o sesión vencida)");
                }
            }
            catch (Exception)
            {
                Conexion(false, "Sin conexión");
            }
        }

        /// <summary>Sube las ventas pendientes y las marca según la respuesta por venta.</summary>
        private async Task EnviarPendientesAsync(int? usuarioId = null)
        {
            if (_enviando)
            {
                return;
            }

            var ventas = _ventasRepo.Pendientes()
                .Where(v => usuarioId == null || v.UsuarioId == usuarioId)
                .ToList();
            var caja = _cajaRepo.Pendientes()
                .Where(c => usuarioId == null || c.UsuarioId == usuarioId)
                .ToList();
            if (ventas.Count == 0 && caja.Count == 0)
            {
                return;
            }

            _enviando = true;
            PuntoConexion.Fill = (Brush)FindResource("WarningBrush");
            TextoEstadoConexion.Text = "Sincronizando " + (ventas.Count + caja.Count) + " registro(s)…";

            try
            {
                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    int enviadas = 0;
                    int errores = 0;
                    int cajaOk = 0;
                    int cajaErr = 0;
                    var rechazadas = new List<string>();

                    // Cada cajero guarda su propio token: las ventas y las cajas se envían con el
                    // del cajero que las hizo (puede haber más de uno por día en el mismo POS).
                    foreach (var grupo in ventas.GroupBy(v => v.UsuarioId))
                    {
                        var sesionCajero = _credenciales.BuscarPorId(grupo.Key);
                        if (sesionCajero == null)
                        {
                            string nombreCajero = grupo.First().UsuarioNombre;
                            foreach (var venta in grupo)
                            {
                                _ventasRepo.RegistrarFallo(venta.IdPedido,
                                    "El cajero " + nombreCajero + " no tiene sesión guardada en este equipo; " +
                                    "debe entrar una vez con internet para poder enviar sus ventas.");
                                errores++;
                            }
                            continue;
                        }

                        var resultado = await api.EnviarVentasAsync(sesionCajero.Token, grupo.ToList());
                        if (!resultado.Ok)
                        {
                            foreach (var venta in grupo)
                            {
                                _ventasRepo.RegistrarFallo(venta.IdPedido, resultado.Error);
                                errores++;
                            }
                            continue;
                        }

                        foreach (var r in resultado.Resultados)
                        {
                            if (r.Ok)
                            {
                                _ventasRepo.MarcarEnviada(r.IdPedido, DateTimeOffset.Now);
                                enviadas++;
                            }
                            else if (r.Codigo == "sin_stock")
                            {
                                // Rechazo de negocio: no se reintenta y se devuelve el stock local.
                                _ventasRepo.MarcarRechazada(r.IdPedido, r.Error);
                                var venta = grupo.FirstOrDefault(v => v.IdPedido == r.IdPedido);
                                if (venta != null)
                                {
                                    try { _catalogo.AplicarVenta(venta, -1); } catch (Exception) { }
                                }
                                rechazadas.Add(r.Error ?? "Sin stock en el servidor.");
                                errores++;
                            }
                            else
                            {
                                _ventasRepo.RegistrarFallo(r.IdPedido, r.Error);
                                errores++;
                            }
                        }
                    }

                    // La caja va después de las ventas: el cierre suma las órdenes del día.
                    foreach (var grupo in caja.GroupBy(c => c.UsuarioId))
                    {
                        var sesionCajero = _credenciales.BuscarPorId(grupo.Key);
                        if (sesionCajero == null)
                        {
                            cajaErr += grupo.Count();
                            continue;
                        }

                        foreach (var registro in grupo)
                        {
                            var resultadoCaja = await api.GuardarCajaAsync(sesionCajero.Token, registro);
                            if (resultadoCaja.Ok)
                            {
                                _cajaRepo.MarcarSincronizada(registro.Id, DateTimeOffset.Now);
                                cajaOk++;
                            }
                            else
                            {
                                cajaErr++;
                            }
                        }
                    }

                    Conexion(true, "En línea");
                    RefrescarPendientes();
                    RefrescarEnviados();

                    if (rechazadas.Count > 0)
                    {
                        MessageBox.Show(this,
                            "El servidor rechazó " + rechazadas.Count + " venta(s) por falta de stock.\n" +
                            "Quedan marcadas como rechazadas y no se reintentarán:\n\n" +
                            string.Join("\n", rechazadas),
                            "Ventas rechazadas", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }

                    if (enviadas > 0)
                    {
                        // Otras cajas pudieron vender entre tanto: se refresca el stock.
                        await RefrescarStockAsync();
                    }

                    int totalOk = enviadas + cajaOk;
                    int totalError = errores + cajaErr;
                    if (totalOk > 0)
                    {
                        Aviso(totalOk + " registro(s) sincronizado(s)" +
                              (totalError > 0 ? ", " + totalError + " con error." : "."));
                        if (enviadas > 0)
                        {
                            await SincronizarAsync(); // el stock cambió: refresca el catálogo
                        }
                    }
                    else if (totalError > 0)
                    {
                        Aviso("No se pudieron enviar " + totalError + " registro(s).");
                    }
                }
            }
            catch (Exception ex)
            {
                Conexion(false, "Sin conexión · " + ex.Message);
            }
            finally
            {
                _enviando = false;
            }
        }

        private void Barra_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                AlternarMaximizar();
                return;
            }

            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void Minimizar_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void Maximizar_Click(object sender, RoutedEventArgs e)
        {
            AlternarMaximizar();
        }

        private void AlternarMaximizar()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        /// <summary>El icono del botón cambia entre maximizar y restaurar.</summary>
        private void Window_StateChanged(object sender, EventArgs e)
        {
            bool maximizada = WindowState == WindowState.Maximized;
            IconoMaximizar.Data = Geometry.Parse(maximizada
                ? "M0,3 L7,3 L7,10 L0,10 Z M3,0 L10,0 L10,7"
                : "M0,0 L10,0 L10,10 L0,10 Z");
            BtnMaximizar.ToolTip = maximizada ? "Restaurar" : "Maximizar";
        }

        private void Cerrar_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>
        /// Consulta api/pos_version.php. Si hay versión nueva, descarga el ZIP, valida el
        /// SHA-256 y lo aplica al cerrar la app.
        /// </summary>
        private async Task BuscarActualizacionAsync(bool silenciosa)
        {
            var resultado = await Actualizador.BuscarAsync(_config.ApiBaseUrl, _config.ApiKey, App.VersionApp);

            if (!resultado.Ok)
            {
                if (!silenciosa)
                {
                    Aviso("No se pudo consultar la actualización: " + (resultado.Error ?? "sin conexión"));
                }
                return;
            }

            if (!resultado.Hay)
            {
                if (!silenciosa)
                {
                    MessageBox.Show(this, "Ya tienes la última versión (" + App.VersionApp + ").",
                        "Actualizar", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            var respuesta = MessageBox.Show(this,
                "Hay una versión nueva: " + resultado.Version + "\n\n" + (resultado.Notas ?? "") +
                "\n\n¿Descargar y aplicar ahora? La app se reiniciará.",
                "Actualización disponible", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (respuesta != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                string zip = Path.Combine(Path.Combine(BasePos.Directorio, "update"), "pos_update.zip");
                PuntoConexion.Fill = (Brush)FindResource("WarningBrush");
                TextoEstadoConexion.Text = "Descargando actualización…";

                await Actualizador.DescargarAsync(resultado.Url, zip);

                if (!Actualizador.VerificarSha256(zip, resultado.Sha256))
                {
                    File.Delete(zip);
                    MessageBox.Show(this,
                        "El archivo descargado no coincide con la firma esperada. No se aplicará.",
                        "Actualización", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                Actualizador.Aplicar(zip, Process.GetCurrentProcess().MainModule.FileName);
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "No se pudo actualizar: " + ex.Message, "Actualización",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task SincronizarAsync(bool forzar = false)
        {
            if (_sincronizando)
            {
                return;
            }
            _sincronizando = true;
            PuntoConexion.Fill = (Brush)FindResource("WarningBrush");
            TextoEstadoConexion.Text = "Sincronizando…";

            try
            {
                using (var api = new PosApiClient(_config.ApiBaseUrl, _config.ApiKey))
                {
                    var hora = await api.HeartbeatAsync(_sesion.Token);
                    if (!hora.HasValue)
                    {
                        Conexion(false, "Sin conexión (o sesión vencida)");
                        return;
                    }

                    Conexion(true, "En línea");

                    // Al iniciar sesión se baja el catálogo completo: la versión guardada puede
                    // ser de otra sesión y el servidor contestaría "sin cambios" con datos viejos.
                    var catalogo = await api.DescargarCatalogoAsync(
                        _sesion.Token, forzar ? null : _catalogo.Version());
                    if (!catalogo.Ok)
                    {
                        TextoEstadoConexion.Text = "En línea · " + catalogo.Error;
                        return;
                    }

                    if (!catalogo.SinCambios)
                    {
                        _catalogo.GuardarCatalogo(
                            catalogo.Productos,
                            catalogo.Clientes,
                            catalogo.Tasas,
                            catalogo.Configuracion,
                            _sesion.SucursalId,
                            catalogo.Version,
                            catalogo.ServidorEn);
                    }

                    // Las tasas se actualizan aparte del catálogo (el BCV cambia durante el día):
                    // se piden siempre al entrar, aunque el catálogo no haya cambiado.
                    var tasas = await api.DescargarTasasAsync(_sesion.Token);
                    if (tasas != null)
                    {
                        _catalogo.GuardarTasas(tasas);
                    }

                    CargarDesdeDisco();
                }
            }
            catch (Exception ex)
            {
                Conexion(false, "Sin conexión · " + ex.Message);
            }
            finally
            {
                _sincronizando = false;
            }
        }

        private void Conexion(bool enLinea, string texto)
        {
            PuntoConexion.Fill = (Brush)FindResource(enLinea ? "MintBrush" : "DangerBrush");
            EstadoConexion(texto);
        }

        private void Aviso(string mensaje)
        {
            EstadoConexion(mensaje);
        }

        /// <summary>El texto del estado va en la barra inferior; el punto del topbar lo repite en su tooltip.</summary>
        private void EstadoConexion(string texto)
        {
            TextoEstadoConexion.Text = texto;
            PuntoConexion.ToolTip = texto;
        }

        private static string AntiguedadLegible(TimeSpan valor)
        {
            if (valor.TotalMinutes < 60)
            {
                return valor.TotalMinutes.ToString("0", CultureInfo.InvariantCulture) + " min";
            }
            if (valor.TotalHours < 48)
            {
                return valor.TotalHours.ToString("0", CultureInfo.InvariantCulture) + " h";
            }
            return valor.TotalDays.ToString("0", CultureInfo.InvariantCulture) + " días";
        }
    }
}
