using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

/// <summary>
/// DataMosher.Core est encore vide (le parseur AVI arrive à l'étape suivante) :
/// ce test ne vérifie rien de spécifique à DataMosher, seulement que la chaîne
/// sous-module → ProjectReference vers DataGlitchCore.Core fonctionne bien de
/// bout en bout depuis ce dépôt-ci.
/// </summary>
public class CoreTests
{
    [Fact]
    public void DataGlitchCore_Is_Reachable_Through_The_Submodule()
    {
        var buf = FileBuffer.FromBytes("x.bin", new byte[] { 1, 2, 3, 4 });
        Assert.Equal(4, buf.Length);
    }
}
