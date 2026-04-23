using ArcGIS.Core.CIM;
using ArcGIS.Core.Data;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Catalog;
using ArcGIS.Desktop.Core;
using ArcGIS.Desktop.Editing;
using ArcGIS.Desktop.Extensions;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;
using ArcGIS.Desktop.Framework.Dialogs;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Layouts;
using ArcGIS.Desktop.Mapping;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TestCut
{
    internal class CutTool : MapTool
    {
        /// <summary>
        /// 由 CutViewModel 在啟動工具前設定目標圖層
        /// </summary>
        public static FeatureLayer TargetLayer { get; set; }

        public CutTool()
        {
            IsSketchTool = true;
            // 使用 Polyline 繪製裁切線
            SketchType = SketchGeometryType.Line;
            SketchOutputMode = SketchOutputMode.Map;
            // 啟用 Z 值感知，讓 Sketch 可帶入 Z 座標
            UseSnapping = true;
        }

        private bool _hasOngoingSketch = false;

        protected override Task OnToolActivateAsync(bool active)
        {
            if (active) _hasOngoingSketch = false;
            return base.OnToolActivateAsync(active);
        }

        protected override Task<bool> OnSketchModifiedAsync()
        {
            _hasOngoingSketch = true;
            return base.OnSketchModifiedAsync();
        }

        protected override Task<bool> OnSketchCanceledAsync()
        {
            if (_hasOngoingSketch)
            {
                // 有未完成的繪製 -> 取消繪製並切換到選取模式
                _hasOngoingSketch = false;
                FrameworkApplication.SetCurrentToolAsync("esri_mapping_selectByRectangleTool");
            }
            else
            {
                // 沒有繪製中的草圖 -> 切換回 exploreTool 工具
                FrameworkApplication.SetCurrentToolAsync("esri_mapping_exploreTool");
            }
            return base.OnSketchCanceledAsync();
        }

        protected override async Task<bool> OnSketchCompleteAsync(Geometry geometry)
        {
            _hasOngoingSketch = false;
            if (TargetLayer == null)
            {
                MessageBox.Show("尚未選取目標圖層，請先在 Cut 面板中選擇面圖層。", "CutTool");
                return false;
            }

            // geometry 為使用者繪製的裁切線（Polyline）
            var cutLine = geometry as Polyline;
            if (cutLine == null)
                return false;

            bool success = await QueuedTask.Run(() =>
            {
                // 取得目前選取的圖徵（若無選取則對全圖層作業）
                var selection = TargetLayer.GetSelection();
                var oidSet = selection.GetObjectIDs().ToList();

                // 若無選取圖徵則提示
                if (oidSet.Count == 0)
                {
                    System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        MessageBox.Show("請先在地圖上選取要裁切的面圖徵。", "CutTool"));
                    return false;
                }

                var editOp = new EditOperation
                {
                    Name = "Split Polygon with Z",
                    ProgressMessage = "裁切面圖徵中...",
                    ShowModalMessageAfterFailure = true
                };

                using (var rowCursor = TargetLayer.Search(
                    new QueryFilter { ObjectIDs = oidSet.ToArray() }))
                {
                    while (rowCursor.MoveNext())
                    {
                        using (var feature = (Feature)rowCursor.Current)
                        {
                            var originalGeom = feature.GetShape() as Polygon;
                            if (originalGeom == null) continue;

                            // 使用 GeometryEngine.Cut() 裁切含 Z 值的多邊形
                            // Pro SDK 的 Cut() 會自動對新頂點做線性插值補 Z 值
                            IReadOnlyList<Geometry> cutResults;
                            try
                            {
                                cutResults = GeometryEngine.Instance.Cut(originalGeom, cutLine);
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"Cut failed for OID {feature.GetObjectID()}: {ex.Message}");
                                continue;
                            }

                            if (cutResults == null || cutResults.Count < 2)
                                continue; // 裁切線未貫穿該圖徵，跳過

                            // 找出面積最大的一塊，用來修改保留原圖徵（保留 OID）
                            var sortedResults = cutResults
                                .Select(g => g as Polygon)
                                .Where(p => p != null)
                                .OrderByDescending(p => Math.Abs(p.Area)) // 比較絕對面積
                                .ToList();

                            if (sortedResults.Count < 2)
                                continue;

                            // 第一塊（面積最大）：修改原圖徵幾何（需指定 Shape 欄位名稱）
                            var shapeFieldName = TargetLayer.GetFeatureClass()
                                .GetDefinition().GetShapeField();
                            editOp.Modify(feature, shapeFieldName, sortedResults[0]);

                            // 第二塊以後（面積較小）：以原圖徵為範本新增（複製所有屬性）
                            for (int i = 1; i < sortedResults.Count; i++)
                            {
                                var newAttribs = new Dictionary<string, object>();

                                // 複製屬性時排除：OID、Shape、GlobalID（需由資料庫自動產生，不可重複）
                                foreach (var field in feature.GetFields())
                                {
                                    if (field.FieldType == FieldType.OID) continue;
                                    if (field.FieldType == FieldType.Geometry) continue;
                                    if (field.FieldType == FieldType.GlobalID) continue; // ← 排除 GlobalID
                                    if (!field.IsEditable) continue;

                                    var val = feature[field.Name];
                                    if (val != null)
                                        newAttribs[field.Name] = val;
                                }

                                editOp.Create(TargetLayer, sortedResults[i], newAttribs);
                            }
                        }
                    }
                }

                return editOp.Execute();
            });

            return success;
        }
    }
}
