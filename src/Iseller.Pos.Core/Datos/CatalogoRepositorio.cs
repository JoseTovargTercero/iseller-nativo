using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Iseller.Pos.Core.Modelos;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Data.SQLite;

namespace Iseller.Pos.Core.Datos
{
    /// <summary>
    /// Lectura/escritura del catálogo local. El catálogo llega como snapshot completo:
    /// se reemplaza entero dentro de una transacción.
    /// </summary>
    public sealed class CatalogoRepositorio
    {
        private readonly string _ruta;

        public CatalogoRepositorio(string ruta = null)
        {
            _ruta = ruta ?? BasePos.RutaArchivo;
        }

        // ── Escritura ──────────────────────────────────────────────────────────────

        public void GuardarCatalogo(
            IEnumerable<Producto> productos,
            IEnumerable<Cliente> clientes,
            Tasas tasas,
            ConfiguracionNegocio configuracion,
            int sucursalId,
            string version,
            DateTimeOffset servidorEn)
        {
            using (var conexion = BasePos.Abrir(_ruta))
            using (var tx = conexion.BeginTransaction())
            {
                Ejecutar(conexion, tx, "DELETE FROM productos; DELETE FROM stock; DELETE FROM combo_items; DELETE FROM clientes;");

                foreach (var p in productos)
                {
                    using (var cmd = conexion.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText =
                            "INSERT INTO productos (id, nombre, nombre_busqueda, codigo_barras, origen, precio_compra, " +
                            "cantidad_unidades, porcentaje, mayor, es_combo, activo, foto, actualizado_en, tasas_json) " +
                            "VALUES (@id, @nombre, @busqueda, @codigo, @origen, @compra, @unidades, @porcentaje, @mayor, " +
                            "@combo, 1, @foto, @fecha, @tasas)";
                        cmd.Parameters.AddWithValue("@id", p.Id);
                        cmd.Parameters.AddWithValue("@nombre", p.Nombre ?? "");
                        cmd.Parameters.AddWithValue("@busqueda", Normalizar(p.Nombre));
                        cmd.Parameters.AddWithValue("@codigo", (object)p.CodigoBarras ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@origen", p.Origen ?? "v");
                        cmd.Parameters.AddWithValue("@compra", p.PrecioCompra);
                        cmd.Parameters.AddWithValue("@unidades", p.CantidadUnidades);
                        cmd.Parameters.AddWithValue("@porcentaje", p.Porcentaje);
                        cmd.Parameters.AddWithValue("@mayor", p.Mayor ?? "0");
                        cmd.Parameters.AddWithValue("@combo", p.EsCombo);
                        cmd.Parameters.AddWithValue("@foto", (object)p.Foto ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@fecha", servidorEn.ToString("o"));
                        cmd.Parameters.AddWithValue("@tasas",
                            p.Tasas == null || p.Tasas.Count == 0 ? (object)DBNull.Value : JsonConvert.SerializeObject(p.Tasas));
                        cmd.ExecuteNonQuery();
                    }

                    InsertarStock(conexion, tx, p.Id, sucursalId, p.Stock);

                    foreach (var item in p.ComboItems ?? new List<ItemCombo>())
                    {
                        using (var cmd = conexion.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText =
                                "INSERT OR REPLACE INTO combo_items (combo_id, nombre, cantidad) " +
                                "VALUES (@combo, @nombre, @cantidad)";
                            cmd.Parameters.AddWithValue("@combo", p.Id);
                            cmd.Parameters.AddWithValue("@nombre", item.Nombre ?? "");
                            cmd.Parameters.AddWithValue("@cantidad", item.Cantidad);
                            cmd.ExecuteNonQuery();
                        }
                    }
                }

                foreach (var c in clientes)
                {
                    using (var cmd = conexion.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText =
                            "INSERT OR REPLACE INTO clientes (cedula, nombre, telefono) VALUES (@cedula, @nombre, @telefono)";
                        cmd.Parameters.AddWithValue("@cedula", c.Cedula ?? "");
                        cmd.Parameters.AddWithValue("@nombre", c.Nombre ?? "");
                        cmd.Parameters.AddWithValue("@telefono", c.Telefono ?? "");
                        cmd.ExecuteNonQuery();
                    }
                }

                GuardarTasas(conexion, tx, tasas);

                // El snapshot trae el stock real; encima se re-descuentan las ventas
                // locales que todavía no llegaron al servidor.
                AplicarPendientes(conexion, tx);

                SetMeta(conexion, tx, "catalogo_version", version ?? "");
                SetMeta(conexion, tx, "catalogo_servidor_en", servidorEn.ToString("o"));
                SetMeta(conexion, tx, "sucursal_id", sucursalId.ToString(CultureInfo.InvariantCulture));
                SetMeta(conexion, tx, "config_tickets", configuracion.Tickets.ToString(CultureInfo.InvariantCulture));
                SetMeta(conexion, tx, "config_bs_ticket", configuracion.BsTicket.ToString(CultureInfo.InvariantCulture));
                SetMeta(conexion, tx, "config_cortes_caja", configuracion.CortesCaja.ToString(CultureInfo.InvariantCulture));
                SetMeta(conexion, tx, "config_registro_clientes", configuracion.RegistroClientes.ToString(CultureInfo.InvariantCulture));
                SetMeta(conexion, tx, "config_limitar_venta_sin_stock", configuracion.LimitarVentaSinStock.ToString(CultureInfo.InvariantCulture));

                tx.Commit();
            }
        }

        public void GuardarTasas(Tasas tasas)
        {
            if (tasas == null)
            {
                return;
            }
            using (var conexion = BasePos.Abrir(_ruta))
            using (var tx = conexion.BeginTransaction())
            {
                GuardarTasas(conexion, tx, tasas);
                tx.Commit();
            }
        }

        private static void GuardarTasas(SQLiteConnection conexion, SQLiteTransaction tx, Tasas tasas)
        {
            if (tasas == null)
            {
                return;
            }
            using (var cmd = conexion.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT OR REPLACE INTO tasas (id, peso_dolar, peso_bolivar, dolar_bolivar, bolivar_peso, bcv, " +
                    "precio_dolar_visible, precio_peso_visible, data_monedas, actualizado_en) " +
                    "VALUES (1, @pd, @pb, @db, @bp, @bcv, @dolarVis, @pesoVis, @monedas, @fecha)";
                cmd.Parameters.AddWithValue("@pd", tasas.PesoDolar);
                cmd.Parameters.AddWithValue("@pb", tasas.PesoBolivar);
                cmd.Parameters.AddWithValue("@db", tasas.DolarBolivar);
                cmd.Parameters.AddWithValue("@bp", tasas.BolivarPeso);
                cmd.Parameters.AddWithValue("@bcv", tasas.Bcv);
                cmd.Parameters.AddWithValue("@dolarVis", tasas.PrecioDolarVisible ? 1 : 0);
                cmd.Parameters.AddWithValue("@pesoVis", tasas.PrecioPesoVisible ? 1 : 0);
                cmd.Parameters.AddWithValue("@monedas",
                    string.IsNullOrWhiteSpace(tasas.DataMonedasJson) ? "{}" : tasas.DataMonedasJson);
                cmd.Parameters.AddWithValue("@fecha",
                    tasas.ActualizadoEn.HasValue ? tasas.ActualizadoEn.Value.ToString("o") : DateTimeOffset.Now.ToString("o"));
                cmd.ExecuteNonQuery();
            }
        }

        private static void InsertarStock(SQLiteConnection conexion, SQLiteTransaction tx, int productoId, int sucursalId, double cantidad)
        {
            using (var cmd = conexion.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT OR REPLACE INTO stock (producto_id, sucursal_id, cantidad) VALUES (@producto, @sucursal, @cantidad)";
                cmd.Parameters.AddWithValue("@producto", productoId);
                cmd.Parameters.AddWithValue("@sucursal", sucursalId);
                cmd.Parameters.AddWithValue("@cantidad", cantidad);
                cmd.ExecuteNonQuery();
            }
        }

        // ── Lectura ────────────────────────────────────────────────────────────────

        /// <summary>Descuenta el stock local de una venta (o lo repone con -1) sin tocar el servidor.</summary>
        public void AplicarVenta(Venta venta, int signo)
        {
            if (venta == null || signo == 0)
            {
                return;
            }
            using (var conexion = BasePos.Abrir(_ruta))
            using (var tx = conexion.BeginTransaction())
            {
                AplicarItems(conexion, tx, venta.ProductosJson, signo);
                tx.Commit();
            }
        }

        /// <summary>
        /// Reemplaza el stock con lo que dice el servidor y vuelve a descontar las ventas
        /// locales que todavía no se enviaron (el snapshot no las incluye).
        /// </summary>
        public void ActualizarStock(IEnumerable<KeyValuePair<int, double>> valores, string version)
        {
            using (var conexion = BasePos.Abrir(_ruta))
            using (var tx = conexion.BeginTransaction())
            {
                if (valores != null)
                {
                    foreach (var par in valores)
                    {
                        using (var cmd = conexion.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "UPDATE stock SET cantidad = @cantidad WHERE producto_id = @id";
                            cmd.Parameters.AddWithValue("@cantidad", par.Value);
                            cmd.Parameters.AddWithValue("@id", par.Key);
                            cmd.ExecuteNonQuery();
                        }
                    }
                }

                AplicarPendientes(conexion, tx);
                SetMeta(conexion, tx, "stock_version", version ?? "");
                tx.Commit();
            }
        }

        /// <summary>Re-aplica las ventas pendientes después de reemplazar el stock.</summary>
        private static void AplicarPendientes(SQLiteConnection conexion, SQLiteTransaction tx)
        {
            using (var cmd = conexion.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT productos_json FROM ventas WHERE estado = @estado";
                cmd.Parameters.AddWithValue("@estado", EstadoVenta.Pendiente);
                using (var lector = cmd.ExecuteReader())
                {
                    var pendientes = new List<string>();
                    while (lector.Read())
                    {
                        pendientes.Add(lector.IsDBNull(0) ? "" : lector.GetString(0));
                    }
                    lector.Close();

                    foreach (var json in pendientes)
                    {
                        AplicarItems(conexion, tx, json, 1);
                    }
                }
            }
        }

        /// <summary>Descuenta cada línea: detal = qty, al mayor = qty por paca.</summary>
        private static void AplicarItems(SQLiteConnection conexion, SQLiteTransaction tx, string productosJson, int signo)
        {
            var items = LeerItems(productosJson);
            foreach (var item in items)
            {
                double cantidad = item.Qty * (item.Mayor == "1" ? Math.Max(1, item.CantidadPaca) : 1);
                if (cantidad <= 0)
                {
                    continue;
                }

                using (var cmd = conexion.CreateCommand())
                {
                    cmd.Transaction = tx;
                    // shortcut: los combos descuentan su propia fila (el servidor descuenta los hijos);
                    // el siguiente refresco de stock lo corrige.
                    cmd.CommandText = "UPDATE stock SET cantidad = cantidad - @cantidad WHERE producto_id = @id";
                    cmd.Parameters.AddWithValue("@cantidad", signo * cantidad);
                    cmd.Parameters.AddWithValue("@id", item.Id);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static List<ItemCarrito> LeerItems(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<ItemCarrito>();
            }
            try
            {
                return JsonConvert.DeserializeObject<List<ItemCarrito>>(json) ?? new List<ItemCarrito>();
            }
            catch (Exception)
            {
                return new List<ItemCarrito>();
            }
        }

        public string Version()
        {
            return Meta("catalogo_version") ?? "";
        }

        public DateTimeOffset? ServidorEn()
        {
            return LeerFecha(Meta("catalogo_servidor_en"));
        }

        public int SucursalId()
        {
            int valor;
            return int.TryParse(Meta("sucursal_id"), out valor) ? valor : 0;
        }

        public ConfiguracionNegocio ObtenerConfiguracion()
        {
            return new ConfiguracionNegocio
            {
                Tickets = Entero("config_tickets"),
                BsTicket = Entero("config_bs_ticket"),
                CortesCaja = Entero("config_cortes_caja"),
                RegistroClientes = Entero("config_registro_clientes"),
                LimitarVentaSinStock = Entero("config_limitar_venta_sin_stock"),
            };
        }

        public Tasas ObtenerTasas()
        {
            using (var conexion = BasePos.Abrir(_ruta))
            using (var cmd = conexion.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT peso_dolar, peso_bolivar, dolar_bolivar, bolivar_peso, bcv, " +
                    "precio_dolar_visible, precio_peso_visible, data_monedas, actualizado_en FROM tasas WHERE id = 1";
                using (var lector = cmd.ExecuteReader())
                {
                    if (!lector.Read())
                    {
                        return null;
                    }
                    return new Tasas
                    {
                        PesoDolar = lector.GetDouble(0),
                        PesoBolivar = lector.GetDouble(1),
                        DolarBolivar = lector.GetDouble(2),
                        BolivarPeso = lector.GetDouble(3),
                        Bcv = lector.GetDouble(4),
                        PrecioDolarVisible = lector.GetInt64(5) == 1,
                        PrecioPesoVisible = lector.GetInt64(6) == 1,
                        DataMonedasJson = lector.IsDBNull(7) ? "{}" : lector.GetString(7),
                        ActualizadoEn = LeerFecha(lector.IsDBNull(8) ? null : lector.GetString(8)),
                    };
                }
            }
        }

        public int ContarProductos()
        {
            using (var conexion = BasePos.Abrir(_ruta))
            using (var cmd = conexion.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM productos";
                return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        public List<Producto> Productos(bool incluirMayor = true)
        {
            return ConsultarProductos(
                "SELECT p.id, p.nombre, p.codigo_barras, p.origen, p.precio_compra, p.cantidad_unidades, " +
                "p.porcentaje, p.mayor, p.es_combo, p.foto, COALESCE(s.cantidad, 0), p.tasas_json " +
                "FROM productos p LEFT JOIN stock s ON s.producto_id = p.id " +
                "WHERE p.id IN (SELECT producto_id FROM stock WHERE sucursal_id = (SELECT valor FROM meta WHERE clave = 'sucursal_id'))" +
                (incluirMayor ? "" : SoloNoMayor),
                null);
        }

        /// <summary>Filtro para quien no puede vender al mayor (el servidor ya lo aplica al descargar).</summary>
        private const string SoloNoMayor = " AND COALESCE(p.mayor, '0') <> '1'";
        private const string SoloMayor = " AND COALESCE(p.mayor, '0') = '1'";

        private static string Filtro(FiltroCatalogo filtro)
        {
            switch (filtro)
            {
                case FiltroCatalogo.SoloMayor:
                    return SoloMayor;
                case FiltroCatalogo.SoloDetal:
                    return SoloNoMayor;
                default:
                    return "";
            }
        }

        /// <summary>
        /// Búsqueda por nombre (sin acentos) o por código de barras.
        /// Si el término es solo dígitos y largo, se busca por código; si tiene letras, solo por
        /// nombre (antes, un dígito dentro del nombre arrastraba coincidencias de códigos).
        /// </summary>
        public List<Producto> Buscar(string termino, int limite = 50, bool incluirMayor = true)
        {
            return Buscar(termino, limite, incluirMayor ? FiltroCatalogo.Todos : FiltroCatalogo.SoloDetal);
        }

        public List<Producto> Buscar(string termino, int limite, FiltroCatalogo filtro)
        {
            string limpio = (termino ?? "").Trim();
            if (limpio.Length == 0)
            {
                return new List<Producto>();
            }

            string soloDigitos = new string(limpio.Where(char.IsDigit).ToArray());
            bool pareceCodigo = soloDigitos.Length >= 6 && limpio.All(char.IsDigit);
            string filtroSql = Filtro(filtro);

            string columnas =
                "SELECT p.id, p.nombre, p.codigo_barras, p.origen, p.precio_compra, p.cantidad_unidades, " +
                "p.porcentaje, p.mayor, p.es_combo, p.foto, COALESCE(s.cantidad, 0), p.tasas_json " +
                "FROM productos p LEFT JOIN stock s ON s.producto_id = p.id ";

            if (pareceCodigo)
            {
                return ConsultarProductos(
                    columnas + "WHERE p.codigo_barras LIKE @codigo ESCAPE '\\'" + filtroSql +
                    " ORDER BY p.nombre LIMIT " + limite.ToString(CultureInfo.InvariantCulture),
                    cmd => cmd.Parameters.AddWithValue("@codigo", "%" + Escapar(soloDigitos) + "%"));
            }

            string normalizado = Normalizar(limpio);
            if (normalizado.Length == 0)
            {
                return new List<Producto>();
            }

            return ConsultarProductos(
                columnas + "WHERE p.nombre_busqueda LIKE @termino ESCAPE '\\'" + filtroSql +
                " ORDER BY CASE WHEN p.codigo_barras = @exacto THEN 0 ELSE 1 END, p.nombre " +
                "LIMIT " + limite.ToString(CultureInfo.InvariantCulture),
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@termino", "%" + Escapar(normalizado) + "%");
                    cmd.Parameters.AddWithValue("@exacto", limpio);
                });
        }

        public Producto BuscarPorCodigo(string codigo, bool incluirMayor = true)
        {
            return BuscarPorCodigo(codigo, incluirMayor ? FiltroCatalogo.Todos : FiltroCatalogo.SoloDetal);
        }

        public Producto BuscarPorCodigo(string codigo, FiltroCatalogo filtro)
        {
            string limpio = (codigo ?? "").Trim();
            if (limpio.Length == 0)
            {
                return null;
            }
            var lista = ConsultarProductos(
                "SELECT p.id, p.nombre, p.codigo_barras, p.origen, p.precio_compra, p.cantidad_unidades, " +
                "p.porcentaje, p.mayor, p.es_combo, p.foto, COALESCE(s.cantidad, 0), p.tasas_json " +
                "FROM productos p LEFT JOIN stock s ON s.producto_id = p.id " +
                "WHERE p.codigo_barras = @codigo" + Filtro(filtro) + " LIMIT 1",
                cmd => cmd.Parameters.AddWithValue("@codigo", limpio));
            return lista.FirstOrDefault();
        }

        public Cliente ObtenerCliente(string cedula)
        {
            if (string.IsNullOrWhiteSpace(cedula))
            {
                return null;
            }
            using (var conexion = BasePos.Abrir(_ruta))
            using (var cmd = conexion.CreateCommand())
            {
                cmd.CommandText = "SELECT cedula, nombre, telefono FROM clientes WHERE cedula = @cedula LIMIT 1";
                cmd.Parameters.AddWithValue("@cedula", cedula.Trim());
                using (var lector = cmd.ExecuteReader())
                {
                    if (!lector.Read())
                    {
                        return null;
                    }
                    return new Cliente
                    {
                        Cedula = lector.GetString(0),
                        Nombre = lector.IsDBNull(1) ? "" : lector.GetString(1),
                        Telefono = lector.IsDBNull(2) ? "" : lector.GetString(2),
                    };
                }
            }
        }

        private List<Producto> ConsultarProductos(string sql, Action<SQLiteCommand> parametros)
        {
            var resultado = new List<Producto>();
            using (var conexion = BasePos.Abrir(_ruta))
            {
                var combos = new Dictionary<int, List<ItemCombo>>();
                using (var cmdCombo = conexion.CreateCommand())
                {
                    cmdCombo.CommandText = "SELECT combo_id, nombre, cantidad FROM combo_items";
                    using (var lector = cmdCombo.ExecuteReader())
                    {
                        while (lector.Read())
                        {
                            int comboId = lector.GetInt32(0);
                            List<ItemCombo> items;
                            if (!combos.TryGetValue(comboId, out items))
                            {
                                items = new List<ItemCombo>();
                                combos[comboId] = items;
                            }
                            items.Add(new ItemCombo
                            {
                                Nombre = lector.IsDBNull(1) ? "" : lector.GetString(1),
                                Cantidad = lector.GetDouble(2),
                            });
                        }
                    }
                }

                using (var cmd = conexion.CreateCommand())
                {
                    cmd.CommandText = sql;
                    if (parametros != null)
                    {
                        parametros(cmd);
                    }
                    using (var lector = cmd.ExecuteReader())
                    {
                        while (lector.Read())
                        {
                            int id = lector.GetInt32(0);
                            List<ItemCombo> items;
                            combos.TryGetValue(id, out items);
                            resultado.Add(new Producto
                            {
                                Id = id,
                                Nombre = lector.GetString(1),
                                CodigoBarras = lector.IsDBNull(2) ? "" : lector.GetString(2),
                                Origen = lector.IsDBNull(3) ? "v" : lector.GetString(3),
                                PrecioCompra = lector.GetDouble(4),
                                CantidadUnidades = lector.GetDouble(5),
                                Porcentaje = lector.GetDouble(6),
                                Mayor = lector.IsDBNull(7) ? "0" : lector.GetString(7),
                                EsCombo = lector.GetInt32(8),
                                Foto = lector.IsDBNull(9) ? "" : lector.GetString(9),
                                Stock = lector.GetDouble(10),
                                Tasas = LeerTasas(lector.IsDBNull(11) ? null : lector.GetString(11)),
                                ComboItems = items ?? new List<ItemCombo>(),
                            });
                        }
                    }
                }
            }
            return resultado;
        }

        // ── Auxiliares ─────────────────────────────────────────────────────────────

        /// <summary>Lee las tasas personalizadas guardadas como JSON (vacío = las del negocio).</summary>
        private static Dictionary<string, double> LeerTasas(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new Dictionary<string, double>();
            }
            try
            {
                return JsonConvert.DeserializeObject<Dictionary<string, double>>(json)
                       ?? new Dictionary<string, double>();
            }
            catch (Exception)
            {
                return new Dictionary<string, double>();
            }
        }

        /// <summary>Mayúsculas y sin acentos, como la búsqueda del POS web.</summary>
        public static string Normalizar(string texto)
        {
            if (string.IsNullOrEmpty(texto))
            {
                return "";
            }
            string descompuesto = texto.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(descompuesto.Length);
            foreach (char c in descompuesto)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }
                if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                {
                    sb.Append(char.ToUpperInvariant(c));
                }
                else
                {
                    sb.Append(' ');
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        private static string Escapar(string valor)
        {
            return valor.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        }

        private static void Ejecutar(SQLiteConnection conexion, SQLiteTransaction tx, string sql)
        {
            using (var cmd = conexion.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }

        private string Meta(string clave)
        {
            using (var conexion = BasePos.Abrir(_ruta))
            using (var cmd = conexion.CreateCommand())
            {
                cmd.CommandText = "SELECT valor FROM meta WHERE clave = @clave LIMIT 1";
                cmd.Parameters.AddWithValue("@clave", clave);
                var valor = cmd.ExecuteScalar();
                return valor == null || valor == DBNull.Value ? null : Convert.ToString(valor, CultureInfo.InvariantCulture);
            }
        }

        private static void SetMeta(SQLiteConnection conexion, SQLiteTransaction tx, string clave, string valor)
        {
            using (var cmd = conexion.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO meta (clave, valor) VALUES (@clave, @valor)";
                cmd.Parameters.AddWithValue("@clave", clave);
                cmd.Parameters.AddWithValue("@valor", valor ?? "");
                cmd.ExecuteNonQuery();
            }
        }

        private int Entero(string clave)
        {
            int valor;
            return int.TryParse(Meta(clave), out valor) ? valor : 0;
        }

        private static DateTimeOffset? LeerFecha(string texto)
        {
            DateTimeOffset valor;
            return DateTimeOffset.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out valor)
                ? (DateTimeOffset?)valor
                : null;
        }
    }

    /// <summary>Productos que puede devolver el buscador segun el modo de venta.</summary>
    public enum FiltroCatalogo
    {
        Todos,
        SoloDetal,
        SoloMayor,
    }
}
