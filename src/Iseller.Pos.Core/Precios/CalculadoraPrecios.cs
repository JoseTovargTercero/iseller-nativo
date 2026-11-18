using System;

namespace Iseller.Pos.Core.Precios
{
    /// <summary>
    /// Port exacto de configurar/_calculadrora_precios.php::calcularPrecios().
    /// Cualquier cambio aqui debe replicarse en el PHP y viceversa.
    /// Los tests de Iseller.Pos.Tests comparan contra valores generados por el PHP real.
    /// </summary>
    public sealed class CalculadoraPrecios
    {
        private readonly ParametrosPrecios _parametros;

        public CalculadoraPrecios(ParametrosPrecios parametros)
        {
            _parametros = parametros ?? throw new ArgumentNullException(nameof(parametros));
        }

        /// <summary>Tasas con las que se calculan los precios (las necesita el carrito).</summary>
        public ParametrosPrecios Parametros
        {
            get { return _parametros; }
        }

        public PreciosCalculados Calcular(ProductoPrecio producto)
        {
            if (producto == null) throw new ArgumentNullException(nameof(producto));

            double cantidadUnidad = producto.CantidadUnidades;
            double precioCompra = producto.PrecioCompra;
            double porcentaje = producto.Porcentaje;
            double cantidadPorPrecio = producto.Mayor == "1" ? 1 : cantidadUnidad;

            // Precio en dolares por unidad (o por paca si es al mayor).
            double precioDolarCompra = precioCompra / cantidadPorPrecio;
            double precioDolarVenta = precioDolarCompra + (precioDolarCompra * porcentaje / 100);

            var precios = CalcularDesdeDolarVenta(producto, precioDolarVenta);

            if (!_parametros.PrecioDolarVisible)
            {
                precios.PrecioVentaDolar = Redondear2(precios.PrecioVentaBs / TasasEfectivas(producto).Bcv);
            }

            return precios;
        }

        /// <summary>
        /// Tasas del negocio con los overrides del producto, igual que tasasDeProducto() del web:
        /// usd_bs cambia Bs y USD a la vez, usd_cop el peso, cop_bs y bs_cop sus pares.
        /// </summary>
        private ParametrosPrecios TasasEfectivas(ProductoPrecio producto)
        {
            if (producto == null || producto.Tasas == null || producto.Tasas.Count == 0)
            {
                return _parametros;
            }

            var efectivas = new ParametrosPrecios
            {
                PesoDolar = _parametros.PesoDolar,
                PesoBolivar = _parametros.PesoBolivar,
                DolarBolivar = _parametros.DolarBolivar,
                BolivarPeso = _parametros.BolivarPeso,
                Bcv = _parametros.Bcv,
                PrecioDolarVisible = _parametros.PrecioDolarVisible,
                PrecioPesoVisible = _parametros.PrecioPesoVisible,
            };

            foreach (var par in producto.Tasas)
            {
                double valor = par.Value;
                if (valor <= 0)
                {
                    continue;
                }
                switch (par.Key)
                {
                    case "usd_bs":
                        efectivas.DolarBolivar = valor;
                        efectivas.Bcv = valor;
                        break;
                    case "usd_cop":
                        efectivas.PesoDolar = valor;
                        break;
                    case "cop_bs":
                        efectivas.PesoBolivar = valor;
                        break;
                    case "bs_cop":
                        efectivas.BolivarPeso = valor;
                        break;
                }
            }

            return efectivas;
        }

        /// <summary>
        /// Calcula pesos y bolivares partiendo de un precio de venta en dolares fijado
        /// a mano (precio especial). El dolar se conserva tal cual se escribio.
        /// </summary>
        public PreciosCalculados CalcularDesdeDolarVenta(ProductoPrecio producto, double precioDolarVenta,
                                                          bool redondearBolivares = false)
        {
            if (producto == null) throw new ArgumentNullException(nameof(producto));

            string origen = producto.Origen;
            var t = TasasEfectivas(producto);

            // Dolar -> pesos, con redondeo a centenas.
            double precioPesoVenta = FormatPeso(precioDolarVenta * t.PesoDolar);

            // Bolivares segun el origen del producto.
            double precioBsVenta;
            if (origen == "c")
            {
                precioBsVenta = (precioPesoVenta / t.PesoBolivar) / 1000;
            }
            else if (origen == "m")
            {
                precioBsVenta = precioDolarVenta * t.Bcv;
            }
            else
            {
                precioBsVenta = precioDolarVenta * t.DolarBolivar;
            }

            double precioBolivarPeso = FormatPeso((precioBsVenta * t.BolivarPeso) * 1000);

            // En PHP el || tiene menor precedencia que ?: y se evalua igual que aqui.
            double valorPesos = (_parametros.PrecioPesoVisible || origen == "c")
                ? precioPesoVenta
                : precioBolivarPeso;

            return new PreciosCalculados
            {
                PrecioVentaDolar = Redondear2(precioDolarVenta),
                PrecioVentaBs = redondearBolivares ? Redondear2(precioBsVenta) : precioBsVenta,
                PrecioVentaPeso = valorPesos
            };
        }

        /// <summary>Port de formatPeso(): minimo 100 y redondeo a la centena mas cercana.</summary>
        private static double FormatPeso(double valor)
        {
            if (valor < 100)
            {
                return 100;
            }

            // PHP convierte a int antes del %, por eso se trunca.
            long residuo = (long)valor % 100;

            if (residuo >= 50)
            {
                return Math.Ceiling(valor / 100) * 100;
            }

            return Math.Floor(valor / 100) * 100;
        }

        /// <summary>Equivalente a round($valor, 2) de PHP.</summary>
        private static double Redondear2(double valor)
        {
            return Math.Round(valor, 2, MidpointRounding.AwayFromZero);
        }
    }
}
