using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DC07Pro.Wpf;

internal sealed class TrayMenuRenderer : Forms.ToolStripProfessionalRenderer
{
    private static readonly Drawing.Color Text = Drawing.Color.FromArgb(238, 243, 244);
    private static readonly Drawing.Color Muted = Drawing.Color.FromArgb(171, 185, 193);

    public TrayMenuRenderer() : base(new TrayColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Text : Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Text;
        base.OnRenderArrow(e);
    }

    private sealed class TrayColors : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Panel = Drawing.Color.FromArgb(25, 30, 35);
        private static readonly Drawing.Color Stroke = Drawing.Color.FromArgb(55, 67, 75);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(41, 54, 62);

        public override Drawing.Color ToolStripDropDownBackground => Panel;
        public override Drawing.Color ImageMarginGradientBegin => Panel;
        public override Drawing.Color ImageMarginGradientMiddle => Panel;
        public override Drawing.Color ImageMarginGradientEnd => Panel;
        public override Drawing.Color MenuBorder => Stroke;
        public override Drawing.Color MenuItemBorder => Hover;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color MenuItemPressedGradientBegin => Hover;
        public override Drawing.Color MenuItemPressedGradientMiddle => Hover;
        public override Drawing.Color MenuItemPressedGradientEnd => Hover;
        public override Drawing.Color SeparatorDark => Stroke;
        public override Drawing.Color SeparatorLight => Stroke;
    }
}
