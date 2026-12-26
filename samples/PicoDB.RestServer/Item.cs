using System;
using PicoDB;

namespace PicoDB.RestServer
{
    /// <summary>
    /// 压测用实体：模拟一条业务记录。BSON 约 200 B（Name/Category/Payload 都是短串）。
    /// 索引 Age 供范围查询走 B-tree；Name 供排序。
    /// </summary>
    [Entity("items")]
    [Index("Age")]
    [Index("Name")]
    public partial class Item
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public string Category { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string Payload { get; set; } = "";
    }
}
