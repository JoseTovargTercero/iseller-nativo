using Iseller.Pos.Core.Utilidades;
using Xunit;

namespace Iseller.Pos.Tests
{
    /// <summary>Misma regla que pbc_codigo_barras_real() del POS web.</summary>
    public class BarrasTests
    {
        [Theory]
        [InlineData("", false)]
        [InlineData("0", false)]
        [InlineData("123", false)]
        [InlineData("000000", false)]
        [InlineData("1111111111", false)]
        [InlineData("SIN CODIGO", false)]
        [InlineData("SINCODIGO", false)]
        [InlineData("7591002000011", true)]
        [InlineData("75971403", true)]
        [InlineData("ABC123", true)]
        [InlineData("  75971403  ", true)]
        public void Solo_los_codigos_reales_cuentan(string codigo, bool esperado)
        {
            Assert.Equal(esperado, Barras.EsReal(codigo));
        }
    }
}
