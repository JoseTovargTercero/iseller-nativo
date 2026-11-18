using System.Collections.Generic;

namespace Iseller.Pos.Core.Precios
{
    /// <summary>Campos de productos que necesita el calculo de precios.</summary>
    public sealed class ProductoPrecio
    {
        public double CantidadUnidades { get; set; }
        public string Origen { get; set; }
        public double PrecioCompra { get; set; }
        public double Porcentaje { get; set; }
        public string Mayor { get; set; }

        /// <summary>Tasas personalizadas del producto (usd_bs, usd_cop, cop_bs, bs_cop).</summary>
        public Dictionary<string, double> Tasas { get; set; }
    }
}
