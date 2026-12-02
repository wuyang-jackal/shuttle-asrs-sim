using UnityEditor;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 货物编号 / 库位码的显示：
    ///  · 默认什么都不显示（场景里 120 件货全挂字会糊成一片）；
    ///  · 在 Hierarchy 或 Scene 里选中某件货（或它被包含在选中层级里）时，
    ///    才在这件货上方画「#0007  A-03-2  第1层 A区」。
    /// </summary>
    static class CargoLabelDrawer
    {
        const float LabelHeight = 0.32f;

        [DrawGizmo(GizmoType.Selected | GizmoType.Active | GizmoType.InSelectionHierarchy)]
        static void DrawCargoLabel(CargoUnit unit, GizmoType type)
        {
            if (unit == null) return;

            Vector3 pos = unit.transform.position + Vector3.up * LabelHeight;
            string text = unit.Code + "  " + unit.LocationCode + "\n" + CargoUnit.FamilyLabel(unit.Family);

            var style = new GUIStyle(EditorStyles.label);
            style.fontSize = 12;
            style.fontStyle = FontStyle.Bold;
            style.normal.textColor = Color.white;
            style.alignment = TextAnchor.UpperCenter;

            Handles.Label(pos, text, style);
        }
    }

    /// <summary>CargoUnit 的 Inspector：把编号、品类、库位码、状态摆在最上面，其余字段照常显示。</summary>
    [CustomEditor(typeof(CargoUnit))]
    public class CargoUnitInspector : Editor
    {
        public override void OnInspectorGUI()
        {
            CargoUnit u = (CargoUnit)target;
            if (u == null) return;

            EditorGUILayout.LabelField("货物信息", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.LabelField("编号", u.Code);
                EditorGUILayout.LabelField("品类", CargoUnit.FamilyLabel(u.Family));
                EditorGUILayout.LabelField("库位码", u.LocationCode);
                EditorGUILayout.LabelField("状态", u.StatusText);
                EditorGUILayout.LabelField("所在层", u.Level > 0 ? ("第 " + u.Level + " 层") : "—");
                EditorGUILayout.LabelField("库位格", u.Cell != null ? u.Cell.Id : "—");
            }

            EditorGUILayout.Space();
            DrawDefaultInspector();
        }
    }
}
