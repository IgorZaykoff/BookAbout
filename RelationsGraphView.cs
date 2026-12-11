using System.Drawing.Drawing2D;
using System.ComponentModel;

namespace BookForm;

// A local WinForms graph: no browser, external service or inference is needed to view saved results.
public sealed class RelationsGraphView : Control
{
    private KinshipGraph? graph;
    private readonly Dictionary<string, PointF> positions = new();
    private readonly List<EdgeGeometry> edges = [];
    private readonly ToolTip tip = new();
    private string? selected, dragging;
    private string? selectedNode;
    private Point mouse;
    private bool panning;
    private bool autoFit = true;
    private float zoom = 1;
    private PointF pan;
    private const float NodeWidth = 156, NodeHeight = 52;
    public event Action<string>? RelationSelected;
    public event Action<string>? NodeSelected;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedRelationId => selected;
    private sealed record EdgeGeometry(KinshipRelation Relation, PointF[] Points, RectangleF Label);

    public RelationsGraphView()
    {
        DoubleBuffered = true; ResizeRedraw = true; TabStop = true;
        BackColor = Color.FromArgb(250, 251, 253);
        AccessibleName = "Граф отношений персонажей";
        SetStyle(ControlStyles.Selectable, true);
    }

    public void SetGraph(KinshipGraph? value)
    {
        bool newBook = graph?.BookId != value?.BookId;
        graph = value;
        if (newBook || value == null) { positions.Clear(); selected = null; selectedNode = null; }
        if (value == null) { edges.Clear(); Invalidate(); return; }
        bool changed = positions.Count != value.Characters.Length || value.Characters.Any(c => !positions.ContainsKey(c.Id));
        if (changed) { LayoutNodes(); Fit(); }
        if (!value.Relations.Any(r => r.Id == selected)) selected = null;
        RebuildEdges(); Invalidate();
    }

    private void LayoutNodes()
    {
        positions.Clear(); if (graph == null) return;
        var adjacency = graph.Characters.ToDictionary(c => c.Id, _ => new HashSet<string>());
        foreach (var r in graph.Relations)
            if (adjacency.ContainsKey(r.SubjectId) && adjacency.ContainsKey(r.ObjectId))
            { adjacency[r.SubjectId].Add(r.ObjectId); adjacency[r.ObjectId].Add(r.SubjectId); }
        var remaining = adjacency.Keys.ToHashSet(); float x = 110, y = 100, rowHeight = 0;
        foreach (var start in graph.Characters.Select(c => c.Id))
        {
            if (!remaining.Remove(start)) continue;
            var component = new List<string>(); var queue = new Queue<string>(); queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue(); component.Add(id);
                foreach (var next in adjacency[id].Order()) if (remaining.Remove(next)) queue.Enqueue(next);
            }
            float radius = component.Count <= 1 ? 0 : Math.Max(145, component.Count * 36);
            float width = radius * 2 + 220, height = radius * 2 + 150;
            if (x > 110 && x + width > 1400) { x = 110; y += rowHeight; rowHeight = 0; }
            for (int i = 0; i < component.Count; i++)
            {
                double a = -Math.PI / 2 + i * 2 * Math.PI / component.Count;
                positions[component[i]] = new(x + radius + (float)Math.Cos(a) * radius, y + radius + (float)Math.Sin(a) * radius);
            }
            x += width; rowHeight = Math.Max(rowHeight, height);
        }
    }

    public void Fit()
    {
        autoFit = true;
        RebuildEdges();
        if (positions.Count == 0 || ClientSize.Width < 20 || ClientSize.Height < 20) return;
        float left = positions.Values.Min(p => p.X) - 110, top = positions.Values.Min(p => p.Y) - 70;
        float right = positions.Values.Max(p => p.X) + 110, bottom = positions.Values.Max(p => p.Y) + 70;
        foreach (var edge in edges)
        {
            left = Math.Min(left, edge.Label.Left - 15); right = Math.Max(right, edge.Label.Right + 15);
            top = Math.Min(top, edge.Label.Top - 15); bottom = Math.Max(bottom, edge.Label.Bottom + 15);
        }
        zoom = Math.Clamp(Math.Min(ClientSize.Width / (right - left), ClientSize.Height / (bottom - top)), .08f, 1.5f);
        pan = new((ClientSize.Width - (right + left) * zoom) / 2, (ClientSize.Height - (bottom + top) * zoom) / 2);
        Invalidate();
    }

    private static PointF Add(PointF a, PointF b) => new(a.X + b.X, a.Y + b.Y);
    private static PointF Sub(PointF a, PointF b) => new(a.X - b.X, a.Y - b.Y);
    private static PointF Mul(PointF a, float f) => new(a.X * f, a.Y * f);
    private static float Length(PointF a) => MathF.Sqrt(a.X * a.X + a.Y * a.Y);
    private static RectangleF Node(PointF p) => new(p.X - NodeWidth / 2, p.Y - NodeHeight / 2, NodeWidth, NodeHeight);
    private static PointF Border(PointF center, PointF toward)
    {
        var d = Sub(toward, center);
        float scale = Math.Min(NodeWidth / 2 / Math.Max(.001f, Math.Abs(d.X)), NodeHeight / 2 / Math.Max(.001f, Math.Abs(d.Y)));
        return Add(center, Mul(d, scale));
    }
    private PointF World(PointF screen) => Mul(Sub(screen, pan), 1 / zoom);
    private PointF ScreenPoint(PointF world) => Add(Mul(world, zoom), pan);

    private void RebuildEdges()
    {
        edges.Clear(); if (graph == null) return;
        foreach (var group in graph.Relations.Where(r => positions.ContainsKey(r.SubjectId) && positions.ContainsKey(r.ObjectId))
            .GroupBy(r => string.CompareOrdinal(r.SubjectId, r.ObjectId) <= 0 ? (r.SubjectId, r.ObjectId) : (r.ObjectId, r.SubjectId)))
        {
            var list = group.OrderBy(r => r.Id).ToArray();
            var canonical = Sub(positions[group.Key.Item2], positions[group.Key.Item1]);
            float distance = Math.Max(1, Length(canonical));
            var normal = new PointF(-canonical.Y / distance, canonical.X / distance);
            for (int i = 0; i < list.Length; i++)
            {
                var r = list[i]; var a = positions[r.SubjectId]; var b = positions[r.ObjectId];
                var control = Add(Mul(Add(a,b),.5f), Mul(normal,(i - (list.Length - 1) / 2f) * 120));
                var first = Border(a, control); var last = Border(b, control);
                var points = Enumerable.Range(0,33).Select(n =>
                {
                    float t = n / 32f; return Add(Add(Mul(first,(1-t)*(1-t)),Mul(control,2*t*(1-t))),Mul(last,t*t));
                }).ToArray();
                var middle = points[16];
                float labelWidth = Math.Clamp(r.Term.Length * 6.5f + 18, 76, 210);
                edges.Add(new(r, points, new(middle.X-labelWidth/2,middle.Y-18,labelWidth,36)));
            }
        }
    }

    public void SelectRelation(string? id)
    {
        selectedNode = null; selected = graph?.Relations.Any(r => r.Id == id) == true ? id : null; Invalidate();
    }
    public void SelectNode(string id){selected=null;selectedNode=id;Invalidate();}
    public string? HitRelation(PointF screen)
    {
        var world = World(screen);
        foreach (var edge in edges.AsEnumerable().Reverse()) if (edge.Label.Contains(world)) return edge.Relation.Id;
        float best = 8 / zoom; string? id = null;
        foreach (var edge in edges)
            for (int i = 1; i < edge.Points.Length; i++)
            {
                var a = edge.Points[i-1]; var v = Sub(edge.Points[i],a); var w = Sub(world,a);
                float t = Math.Clamp((v.X*w.X+v.Y*w.Y)/Math.Max(.001f,v.X*v.X+v.Y*v.Y),0,1);
                float d = Length(Sub(world,Add(a,Mul(v,t))));
                if (d < best) { best = d; id = edge.Relation.Id; }
            }
        return id;
    }
    public PointF? RelationLabelCenter(string id)
    {
        var edge = edges.FirstOrDefault(e => e.Relation.Id == id);
        return edge == null ? null : ScreenPoint(new(edge.Label.Left+edge.Label.Width/2,edge.Label.Top+edge.Label.Height/2));
    }
    public void ZoomBy(float factor) => ZoomAt(new(ClientSize.Width/2f,ClientSize.Height/2f),factor);
    private void ZoomAt(PointF screen,float factor)
    {
        autoFit = false;
        var anchor = World(screen); zoom = Math.Clamp(zoom * factor,.08f,4); pan = Sub(screen,Mul(anchor,zoom)); Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); var g = e.Graphics;
        if (graph == null || positions.Count == 0)
        {
            TextRenderer.DrawText(g,"Связей пока нет.\nЗапустите анализ или откройте сохранённые результаты.",Font,ClientRectangle,Color.DimGray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak); return;
        }
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TranslateTransform(pan.X,pan.Y); g.ScaleTransform(zoom,zoom);
        // Keep letters legible in the compact preview; full labels are also available on hover.
        using var font = new Font("Segoe UI",9 / Math.Min(1,zoom));
        using var nodeFont = new Font("Segoe UI",10 / Math.Min(1,zoom),FontStyle.Bold);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        foreach (var edge in edges.OrderBy(e => e.Relation.Id == selected))
        {
            bool active = edge.Relation.Id == selected;
            Color color = active ? Color.FromArgb(25,93,190) : edge.Relation.Status == "ambiguous" ? Color.FromArgb(174,112,33) : Color.FromArgb(103,118,138);
            using var pen = new Pen(color,active ? 3.5f : 1.7f);
            if(edge.Relation.Status == "ambiguous") pen.DashStyle = DashStyle.Dash;
            g.DrawLines(pen,edge.Points);
            if(!edge.Relation.Symmetric)
            {
                var end = edge.Points[^1]; var v = Sub(end,edge.Points[^3]); v = Mul(v,1/Math.Max(1,Length(v)));
                var normal = new PointF(-v.Y,v.X); var tail = Sub(end,Mul(v,12));
                using var arrow = new SolidBrush(color); g.FillPolygon(arrow,[end,Add(tail,Mul(normal,5)),Sub(tail,Mul(normal,5))]);
            }
        }
        foreach(var edge in edges.OrderBy(e => e.Relation.Id == selected))
        {
            bool active = edge.Relation.Id == selected;
            using var fill = new SolidBrush(active ? Color.FromArgb(222,236,255) : BackColor);
            g.FillRectangle(fill,edge.Label);
            using var ink = new SolidBrush(active ? Color.FromArgb(20,76,150) : Color.FromArgb(48,59,75));
            g.DrawString(edge.Relation.Term,font,ink,edge.Label,center);
        }
        foreach(var person in graph.Characters)
        {
            if(!positions.TryGetValue(person.Id,out var p))continue;
            bool related = person.Id == selectedNode || graph.Relations.Any(r => r.Id == selected && (r.SubjectId == person.Id || r.ObjectId == person.Id));
            var box = Node(p); using var fill = new SolidBrush(related ? Color.FromArgb(231,240,255) : Color.White);
            using var pen = new Pen(related ? Color.FromArgb(25,93,190) : Color.FromArgb(159,172,190),related ? 2 : 1);
            g.FillEllipse(fill,box); g.DrawEllipse(pen,box);
            g.DrawString(person.Name,nodeFont,Brushes.Black,RectangleF.Inflate(box,-12,-5),center);
        }
    }
    protected override void OnResize(EventArgs e) { base.OnResize(e); if(autoFit)Fit(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e); Focus(); mouse=e.Location;
        if(e.Button != MouseButtons.Left)return;
        dragging = positions.FirstOrDefault(p => Node(p.Value).Contains(World(e.Location))).Key;
        if(dragging != null) { autoFit=false; Capture=true; SelectNode(dragging); NodeSelected?.Invoke(dragging); return; }
        var id = HitRelation(e.Location);
        if(id != null) { SelectRelation(id); RelationSelected?.Invoke(id); }
        else { autoFit=false; panning=true; Capture=true; }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var delta = new PointF(e.X-mouse.X,e.Y-mouse.Y); mouse=e.Location;
        if(dragging != null) { positions[dragging]=Add(positions[dragging],Mul(delta,1/zoom)); RebuildEdges(); Invalidate(); }
        else if(panning) { pan=Add(pan,delta); Invalidate(); }
        else
        {
            var id=HitRelation(e.Location); Cursor=id==null ? Cursors.Default : Cursors.Hand;
            var relation=graph?.Relations.FirstOrDefault(r=>r.Id==id);
            string text=relation==null ? "Колесо — масштаб; перетаскивание — перемещение" :
                $"{graph!.Characters.First(c=>c.Id==relation.SubjectId).Name} {(relation.Symmetric ? "↔" : "→")} {graph.Characters.First(c=>c.Id==relation.ObjectId).Name}: {relation.Term}\nНажмите для просмотра цитат";
            var node=positions.FirstOrDefault(p=>Node(p.Value).Contains(World(e.Location))).Key;
            if(node!=null && graph?.Characters.FirstOrDefault(c=>c.Id==node) is {} item)text=item.Name+"\n"+item.Description;
            if(tip.GetToolTip(this)!=text) tip.SetToolTip(this,text);
        }
    }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging=null;panning=false;Capture=false; }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); ZoomAt(e.Location,e.Delta>0 ? 1.15f : 1/1.15f); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if(!Capture){dragging=null;panning=false;} }
    protected override void Dispose(bool disposing) { if(disposing)tip.Dispose();base.Dispose(disposing); }
}
