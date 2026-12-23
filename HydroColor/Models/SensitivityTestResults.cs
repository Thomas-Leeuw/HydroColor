using HydroColor.Controls;

namespace HydroColor.Models
{
    // One line of the sensitivity test's list of checks
    public class SensitivityCheckRow
    {
        public string Name { get; set; } = "";
        public string Red { get; set; } = "";
        public string Green { get; set; } = "";
        public string Blue { get; set; } = "";
        public string Single { get; set; } = "";   // the value of a check that has one value for all colors
        public string Result { get; set; } = "";
        public Color ResultColor { get; set; } = Colors.White;
    }

    // What the sensitivity test page shows after a run
    public class SensitivityTestResults
    {
        public string Text { get; set; } = "";          // everything as text: what Copy and Email send
        public string Result { get; set; } = "";
        public Color ResultColor { get; set; } = Colors.Gray;
        public string Explanation { get; set; } = "";
        public List<SensitivityCheckRow> Checks { get; set; } = new();
        public string LimitsText { get; set; } = "";
        public string NotesText { get; set; } = "";
        public ScatterChartDrawable SignalChart { get; set; }
        public ExposureBarDrawable TimingBar { get; set; }
        public string DetailsText { get; set; } = "";   // the tables below the notes
        public string DeviceText { get; set; } = "";

        public bool HasExplanation => Explanation != "";
        public bool HasChecks => Checks.Count > 0;
        public bool HasNotes => NotesText != "";
        public bool HasSignalChart => SignalChart != null;
        public bool HasTimingBar => TimingBar != null;
        public double TimingBarHeight => TimingBar != null && TimingBar.HasCurve ? 180 : 70;   // taller with the curve under the bar
        public bool HasDetails => DetailsText != "";
    }
}
