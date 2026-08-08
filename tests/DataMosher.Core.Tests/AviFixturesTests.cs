namespace DataMosher.Core.Tests;

/// <summary>
/// Calibre l'oracle <see cref="AviFixtures.Decode"/> sur un fichier SAIN
/// avant de s'y fier sur un fichier volontairement bendé (tâche à venir) —
/// si ces assertions-là dérivent un jour, inutile de chercher le bug côté
/// destruction d'octets.
/// </summary>
public class AviFixturesTests
{
    [Fact]
    public void Decode_Reports_Zero_Errors_And_The_Full_Frame_Count_On_A_Fresh_Fixture()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);

        var report = AviFixtures.Decode(bytes);

        Assert.True(report.Clean, $"stderr inattendu :\n{report.Stderr}");
        Assert.Equal(0, report.ErrorLines);
        Assert.Equal(20, report.DecodedFrames);
    }

    [Fact]
    public void DecodeErrors_Stays_Empty_On_A_Fresh_Fixture()
    {
        // Façade conservée pour les tests existants (AviWriterTests) : ne
        // doit pas changer de comportement sur un fichier sain.
        var bytes = AviFixtures.Generate();

        Assert.Equal("", AviFixtures.DecodeErrors(bytes));
    }
}
