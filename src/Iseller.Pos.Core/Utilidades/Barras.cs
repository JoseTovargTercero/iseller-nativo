namespace Iseller.Pos.Core.Utilidades
{
    /// <summary>
    /// Códigos de barras "reales", igual que pbc_codigo_barras_real() del POS web:
    /// los rellenos del campo (0, 123, "SIN CODIGO", 000000) no cuentan.
    /// </summary>
    public static class Barras
    {
        public static bool EsReal(string codigo)
        {
            string limpio = (codigo ?? "").Trim();
            if (limpio.Length < 6)
            {
                return false;
            }

            bool tieneDigito = false;
            foreach (char c in limpio)
            {
                if (char.IsDigit(c))
                {
                    tieneDigito = true;
                    break;
                }
            }
            if (!tieneDigito)
            {
                return false;
            }

            for (int i = 1; i < limpio.Length; i++)
            {
                if (limpio[i] != limpio[0])
                {
                    return true;
                }
            }

            return false;
        }
    }
}
